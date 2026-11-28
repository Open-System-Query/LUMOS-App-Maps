using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using LUMOS.UI;
using LUMOS.Core;

using LUMOS.Sdk;
namespace LUMOS.App.Maps;

public sealed record MapPlacePin(
    String Id,
    String Name,
    String Detail,
    Double Latitude,
    Double Longitude);

/// <summary>
/// 100% Pure .NET 11 NativeAOT OpenStreetMap Slippy-Tile Maps application for LUMOS OS.
/// Supports smooth touch drag-to-pan, zoom (z=2..18), real OSM PNG tile rendering with
/// persistent disk cache (/data/lumos/MapTiles/), real Nominatim place search via the
/// LUMOS keyboard, saved pins (/data/lumos/map_pins.cfg), live scale bar, and live
/// magnetometer compass heading indicator.
/// </summary>
public sealed class LumosMapsApp : IDisposable
{
    private const String PinsStorePath = "/data/lumos/map_pins.cfg";
    private const String TileCacheDir = "/data/lumos/MapTiles";
    private const Int32 MaxRamTiles = 72;

    private static readonly HttpClient SharedHttp = CreateHttpClient();
    private static readonly SemaphoreSlim TileNetSlots = new(4, 4);

    private readonly ILumosAppContext _rt;
    private readonly Object _tileLock = new();
    private readonly Dictionary<String, RgbaImage> _tileRam = new(StringComparer.Ordinal);
    private readonly LinkedList<String> _tileLru = new();
    private readonly HashSet<String> _inFlight = new(StringComparer.Ordinal);
    private readonly Dictionary<String, Int64> _retryAfterMs = new(StringComparer.Ordinal);
    private readonly List<MapPlacePin> _pins = [];
    private readonly List<MapPlacePin> _searchResults = [];

    // Viewport Web Mercator state (default: Amsterdam)
    private Double _centerLat = 52.3676;
    private Double _centerLon = 4.9041;
    private Int32 _zoom = 13;
    private Int32 _tileRenderPx = 320;
    private Int32 _mapTopY;
    private Int32 _mapBottomY;
    private Int32 _floatCtrlLeftX;
    private Int32 _floatCtrlBottomY;
    private Int32 _bannerRightX;
    private Int32 _bannerBottomY;
    private Boolean _isPanning;
    private Double _panStartWorldX;
    private Double _panStartWorldY;

    // Live hardware compass heading & GNSS location
    private Boolean _showCompass = true;
    private Double _headingDeg;
    private Boolean _hasHeading;
    private Int64 _lastCompassPollMs;
    private Boolean _centeredOnFix;
    private Boolean _pendingJumpToFix;
    private LocationFix _lastLocation = new(false, 0, 0, 0, 0, 0, 0, "None", DateTime.MinValue);

    // Overlays (0=Map, 1=Search, 2=Saved Places)
    private Int32 _overlayMode;
    private String _searchQuery = String.Empty;
    private String _searchError = String.Empty;
    private Boolean _searchKeyboardOpen;
    private Boolean _isSearching;
    private Boolean _overflowOpen;
    private String _activePinId = String.Empty;
    private String _statusText = String.Empty;
    private Int64 _statusExpireMs;
    private String _lastTileError = String.Empty;
    private Int32 _loadedTileCount;
    private volatile Boolean _dirty;
    private Boolean _disposed;

    public Boolean IsCapturingDrag => _isPanning;

    public Boolean NeedsPeriodicTick
    {
        get
        {
            Boolean hasInFlight;
            lock (_tileLock) { hasInFlight = _inFlight.Count > 0; }
            return _showCompass ||
                   _isSearching ||
                   hasInFlight ||
                   _dirty ||
                   _statusExpireMs > Environment.TickCount64;
        }
    }

    public Boolean ConsumeDirty()
    {
        if (!_dirty) return false;
        _dirty = false;
        return true;
    }

    public LumosMapsApp(ILumosAppContext rt)
    {
        _rt = rt;
        _rt.Network.ReadWifiSnapshot();
        LumosTimeSync.TriggerBackgroundSync();
        LoadPins();
        PollCompassHeading();
    }

    public void Tick()
    {
        if (_showCompass && _overlayMode == 0)
        {
            Int64 now = Environment.TickCount64;
            if (now - _lastCompassPollMs >= 220)
            {
                _lastCompassPollMs = now;
                PollCompassHeading();
            }
        }
    }

    private void PollCompassHeading()
    {
        _rt.Sensors.RequestRefresh();
        _rt.Location.RequestRefresh();
        LocationFix fix = _rt.Location.ReadLastFix();
        _lastLocation = fix;
        if (fix.HasFix)
        {
            if (!_centeredOnFix || _pendingJumpToFix)
            {
                Boolean wasPending = _pendingJumpToFix;
                _centeredOnFix = true;
                _pendingJumpToFix = false;
                _centerLat = fix.Latitude;
                _centerLon = fix.Longitude;
                _zoom = wasPending ? Math.Max(_zoom, 16) : 15;
                if (wasPending)
                {
                    ShowStatus($"Current location (±{fix.AccuracyMeters:F0} m)");
                }

                _dirty = true;
            }
        }

        HardwareSensorsSnapshot snap = _rt.Sensors.ReadSnapshot();
        _hasHeading = snap.HasMag;
        if (snap.HasMag)
        {
            _headingDeg = snap.HeadingDegrees;
        }
    }

    public Boolean TryBeginPointerDown(Int32 x, Int32 y)
    {
        if (_overlayMode != 0 || _overflowOpen) return false;
        if (y < _mapTopY || y >= _mapBottomY || x < 0 || x >= _rt.Display.Canvas.Width) return false;

        // Leave floating right-edge controls (compass, +, -) and top-left retry pill clickable!
        if (_floatCtrlLeftX > 0 && x >= _floatCtrlLeftX && y <= _floatCtrlBottomY) return false;
        if (_bannerRightX > 0 && x <= _bannerRightX && y <= _bannerBottomY) return false;

        _isPanning = true;
        _panStartWorldX = LonToTileX(_centerLon, _zoom) * _tileRenderPx;
        _panStartWorldY = LatToTileY(_centerLat, _zoom) * _tileRenderPx;
        return true;
    }

    public Boolean TryDragMove(Int32 x, Int32 y, Int32 dx, Int32 dy)
    {
        if (!_isPanning || _overlayMode != 0) return false;
        if (dx == 0 && dy == 0) return true;

        // dx, dy are cumulative displacement from pointer DOWN -> exact 1:1 finger-locked panning!
        Double scaleTiles = Math.Pow(2.0, _zoom);
        Double worldPx = scaleTiles * Math.Max(128, _tileRenderPx);

        Double nextPxX = ((_panStartWorldX - dx) % worldPx + worldPx) % worldPx;
        Double nextPxY = Math.Clamp(_panStartWorldY - dy, 1.0, worldPx - 1.0);

        _centerLon = TileXToLon(nextPxX / _tileRenderPx, _zoom);
        _centerLat = Math.Clamp(TileYToLat(nextPxY / _tileRenderPx, _zoom), -85.0, 85.0);
        return true;
    }

    public Boolean TryDragEnd(Int32 x, Int32 y)
    {
        if (!_isPanning) return false;
        _isPanning = false;
        return true;
    }

    public Boolean OnHardwareBack()
    {
        if (_overflowOpen)
        {
            _overflowOpen = false;
            return true;
        }

        if (_overlayMode != 0)
        {
            if (_searchKeyboardOpen)
            {
                _searchKeyboardOpen = false;
                return true;
            }

            _overlayMode = 0;
            return true;
        }

        return false;
    }

    public Boolean HandleAction(LiteAction action, Int32 param, String? strParam)
    {
        switch (action)
        {
            case LiteAction.AppBarToggleOverflow:
                _overflowOpen = !_overflowOpen;
                return true;

            case LiteAction.MapsZoomIn:
                _overflowOpen = false;
                if (_zoom < 18)
                {
                    _zoom++;
                    ShowStatus($"Zoom {_zoom}");
                }

                return true;

            case LiteAction.MapsZoomOut:
                _overflowOpen = false;
                if (_zoom > 2)
                {
                    _zoom--;
                    ShowStatus($"Zoom {_zoom}");
                }

                return true;

            case LiteAction.MapsCenterLocation:
                _overflowOpen = false;
                _overlayMode = 0;
                if (!_rt.Location.IsEnabled)
                {
                    ShowStatus("Location is off · Enable in Action Center");
                    return true;
                }

                _rt.Location.RequestRefresh();
                LocationFix loc = _rt.Location.ReadLastFix();
                _lastLocation = loc;
                if (loc.HasFix)
                {
                    _centeredOnFix = true;
                    _pendingJumpToFix = false;
                    _centerLat = loc.Latitude;
                    _centerLon = loc.Longitude;
                    _zoom = Math.Max(_zoom, 16);
                    ShowStatus($"Current location (±{loc.AccuracyMeters:F0} m)");
                }
                else
                {
                    _pendingJumpToFix = true;
                    ShowStatus("Finding your location...");
                }

                _dirty = true;
                return true;

            case LiteAction.MapsOpenSearch:
                _overflowOpen = false;
                _overlayMode = 1;
                _searchKeyboardOpen = true;
                return true;

            case LiteAction.MapsOpenPlaces:
                _overflowOpen = false;
                _overlayMode = 2;
                _searchKeyboardOpen = false;
                return true;

            case LiteAction.MapsCloseOverlay:
                _overlayMode = 0;
                _searchKeyboardOpen = false;
                return true;

            case LiteAction.MapsFocusSearch:
                _searchKeyboardOpen = true;
                return true;

            case LiteAction.MapsSubmitSearch:
                _searchKeyboardOpen = false;
                TriggerPlaceSearch(_searchQuery);
                return true;

            case LiteAction.MapsPickResult:
                if (param >= 0 && param < _searchResults.Count)
                {
                    MapPlacePin p = _searchResults[param];
                    _centerLat = p.Latitude;
                    _centerLon = p.Longitude;
                    _zoom = 14;
                    if (!_pins.Exists(x => Math.Abs(x.Latitude - p.Latitude) < 0.0005 && Math.Abs(x.Longitude - p.Longitude) < 0.0005))
                    {
                        _pins.Insert(0, p);
                        SavePins();
                    }

                    _activePinId = p.Id;
                    _overlayMode = 0;
                    _searchKeyboardOpen = false;
                    ShowStatus(p.Name);
                }

                return true;

            case LiteAction.MapsSelectPin:
                if (param >= 0 && param < _pins.Count)
                {
                    MapPlacePin p = _pins[param];
                    _centerLat = p.Latitude;
                    _centerLon = p.Longitude;
                    _zoom = Math.Max(_zoom, 13);
                    _activePinId = p.Id;
                    _overlayMode = 0;
                    ShowStatus(p.Name);
                }

                return true;

            case LiteAction.MapsDropPin:
            {
                _overflowOpen = false;
                String id = $"pin_{DateTime.UtcNow:yyyyMMddHHmmssfff}";
                String coords = $"{_centerLat:F4}, {_centerLon:F4}";
                MapPlacePin pin = new(id, $"Dropped pin {_pins.Count + 1}", coords, _centerLat, _centerLon);
                _pins.Insert(0, pin);
                SavePins();
                _activePinId = id;
                ShowStatus($"Pinned {coords}");
                return true;
            }

            case LiteAction.MapsDeletePin:
                if (param >= 0 && param < _pins.Count)
                {
                    _pins.RemoveAt(param);
                    SavePins();
                }

                return true;

            case LiteAction.MapsToggleCompass:
                _overflowOpen = false;
                _showCompass = !_showCompass;
                ShowStatus(_showCompass ? "Compass overlay on" : "Compass overlay off");
                return true;

            case LiteAction.MapsClearCache:
                _overflowOpen = false;
                ClearTileCache();
                ShowStatus("Map tile cache cleared");
                return true;

            case LiteAction.MapsRetry:
                _overflowOpen = false;
                _rt.Network.ReadWifiSnapshot();
                LumosTimeSync.TriggerBackgroundSync(force: true);
                lock (_tileLock)
                {
                    _retryAfterMs.Clear();
                    _lastTileError = String.Empty;
                }

                ShowStatus("Reloading map tiles...");
                return true;

            case LiteAction.KeyChar:
                if (_overlayMode == 1 && _searchKeyboardOpen && !String.IsNullOrEmpty(strParam) && _searchQuery.Length < 48)
                {
                    _searchQuery += strParam;
                }

                return true;

            case LiteAction.KeyBackspace:
                if (_overlayMode == 1 && _searchKeyboardOpen && _searchQuery.Length > 0)
                {
                    _searchQuery = _searchQuery[..^1];
                }

                return true;

            case LiteAction.KeyEnter:
                if (_overlayMode == 1)
                {
                    _searchKeyboardOpen = false;
                    TriggerPlaceSearch(_searchQuery);
                }

                return true;

            default:
                return false;
        }
    }

    public void Render(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH)
    {
        fb.FillRect(0, 0, fb.Width, fb.Height, th.Bg);
        Int32 pad = LumuiChrome.PagePad(fb);
        Int32 fw = fb.Width - (pad * 2);

        if (!_rt.System.Permissions.IsGranted("maps", LumosPermission.HardwareNetwork))
        {
            Int32 py = LumuiChrome.DrawPageHeader(fb, hits, th, barH, "NAVIGATION", "Maps");
            fb.FillRect(pad, py + fb.Sc(8), fw, fb.Sc(132), th.Surface);
            fb.FillRect(pad, py + fb.Sc(8), fb.Sc(4), fb.Sc(132), th.Danger);
            fb.DrawText(pad + fb.Sc(16), py + fb.Sc(40), "Network access disabled", fb.Sc(18), 2, th.Ink, fw - fb.Sc(32));
            fb.DrawText(pad + fb.Sc(16), py + fb.Sc(68), "Enable network permission in Settings → Permissions.", fb.Sc(12), 0, th.Ink2, fw - fb.Sc(32));
            LumuiChrome.DrawIconLabelButton(fb, hits, pad + fb.Sc(16), py + fb.Sc(86), fb.Sc(182), fb.Sc(38), th.Accent, 0, FramebufferCanvas.Hex(0xFFFFFF), LumuiDesignTokens.Glyphs.Shield, 3, "Open permissions", LiteAction.PermJumpSettings);
            return;
        }

        if (_overlayMode == 1)
        {
            RenderSearchOverlay(fb, hits, th, barH, navH, pad, fw);
            return;
        }

        if (_overlayMode == 2)
        {
            RenderPlacesOverlay(fb, hits, th, barH, navH, pad, fw);
            return;
        }

        Int32 headerBottom = LumuiChrome.DrawPageHeader(fb, hits, th, barH, "NAVIGATION", "Maps");
        Int32 appBarH = LumuiChrome.AppBarHeight(fb);
        _mapTopY = headerBottom;
        _mapBottomY = fb.Height - navH - appBarH;
        _tileRenderPx = Math.Clamp(fb.Sc(136), 192, 384);

        RenderSlippyTileViewport(fb, th, 0, _mapTopY, fb.Width, Math.Max(fb.Sc(120), _mapBottomY - _mapTopY));

        // Real dynamic Web Mercator metric scale bar (meters/px = 156543.03392 * cos(lat) / (2^z * (tileRenderPx / 256)))
        Int32 infoH = fb.Sc(24);
        Int32 infoY = _mapBottomY - infoH - fb.Sc(8);
        Double metersPerPx = (156543.03392 * Math.Cos(_centerLat * (Math.PI / 180.0))) / (Math.Pow(2.0, _zoom) * (_tileRenderPx / 256.0));
        (Int32 scaleBarPx, String scaleLabel) = ComputeMetricScaleBar(metersPerPx, fb.Sc(64), fb.Sc(132));
        Int32 sbY = infoY - fb.Sc(26);
        Int32 sbX = fb.Sc(10);
        Int32 sbPadW = scaleBarPx + fb.Sc(16);
        fb.FillRect(sbX, sbY, sbPadW, fb.Sc(22), FramebufferCanvas.Rgba(12, 16, 22, 195));
        fb.FillRect(sbX + fb.Sc(8), sbY + fb.Sc(15), scaleBarPx, fb.Sc(2), FramebufferCanvas.Hex(0xE8EEF8));
        fb.FillRect(sbX + fb.Sc(8), sbY + fb.Sc(10), fb.Sc(2), fb.Sc(7), FramebufferCanvas.Hex(0xE8EEF8));
        fb.FillRect(sbX + fb.Sc(8) + scaleBarPx - fb.Sc(2), sbY + fb.Sc(10), fb.Sc(2), fb.Sc(7), FramebufferCanvas.Hex(0xE8EEF8));
        fb.DrawText(sbX + fb.Sc(12), sbY + fb.Sc(12), scaleLabel, fb.Sc(9.5f), 1, FramebufferCanvas.Hex(0xE8EEF8), scaleBarPx);

        // Subtle coordinate & zoom telemetry strip at bottom-left of map
        String coordStr = $"{_centerLat:F4}°, {_centerLon:F4}°  ·  z{_zoom}  ·  © OpenStreetMap";
        Int32 cw = Math.Min(fb.Width - fb.Sc(20), fb.MeasureText(coordStr, fb.Sc(10), 1) + fb.Sc(16));
        fb.FillRect(fb.Sc(10), infoY, cw, infoH, FramebufferCanvas.Rgba(12, 16, 22, 195));
        fb.DrawText(fb.Sc(18), infoY + fb.Sc(16), coordStr, fb.Sc(10), 1, FramebufferCanvas.Hex(0xE8EEF8), cw - fb.Sc(12));

        // Floating right-edge map controls: Compass pill + touchable '+' / '-' zoom circles
        Int32 cr = fb.Sc(20);
        Int32 ccx = fb.Width - fb.Sc(30);
        Int32 ctrlY = _mapTopY + fb.Sc(30);
        _floatCtrlLeftX = ccx - cr - fb.Sc(8);
        if (_showCompass)
        {
            fb.FillCircle(ccx, ctrlY, cr, FramebufferCanvas.Rgba(12, 16, 22, 200));
            fb.CircleOutline(ccx, ctrlY, cr, fb.Sc(1.4f), FramebufferCanvas.Rgba(255, 255, 255, 160));
            if (_hasHeading)
            {
                Double rad = (-90.0 - _headingDeg) * (Math.PI / 180.0);
                Int32 nLen = cr - fb.Sc(6);
                fb.DrawThickLine(ccx, ctrlY, (Single)(ccx + (nLen * Math.Cos(rad))), (Single)(ctrlY + (nLen * Math.Sin(rad))), fb.Sc(2.4f), th.Accent);
                fb.DrawThickLine(ccx, ctrlY, (Single)(ccx - ((nLen * 0.5) * Math.Cos(rad))), (Single)(ctrlY - ((nLen * 0.5) * Math.Sin(rad))), fb.Sc(1.8f), FramebufferCanvas.Hex(0xDCE4F0));
            }
            else
            {
                fb.DrawGlyphCentered(ccx, ctrlY, LumuiDesignTokens.Glyphs.Compass, fb.Sc(14), 3, FramebufferCanvas.Hex(0xDCE4F0));
            }

            LiteUiPrimitives.AddHit(fb, hits, ccx - cr - fb.Sc(4), ctrlY - cr - fb.Sc(4), (cr * 2) + fb.Sc(8), (cr * 2) + fb.Sc(8), LiteAction.MapsToggleCompass);
            ctrlY += (cr * 2) + fb.Sc(12);
        }

        // Floating Zoom In (+) and Zoom Out (-) pills
        Int32 zr = fb.Sc(19);
        fb.FillCircle(ccx, ctrlY, zr, FramebufferCanvas.Rgba(12, 16, 22, _zoom < 18 ? (Byte)200 : (Byte)110));
        fb.CircleOutline(ccx, ctrlY, zr, fb.Sc(1.3f), FramebufferCanvas.Rgba(255, 255, 255, 160));
        fb.DrawGlyphCentered(ccx, ctrlY, LumuiDesignTokens.Glyphs.Plus, fb.Sc(14), 3, _zoom < 18 ? FramebufferCanvas.Hex(0xFFFFFF) : FramebufferCanvas.Rgba(255, 255, 255, 110));
        if (_zoom < 18)
        {
            LiteUiPrimitives.AddHit(fb, hits, ccx - zr - fb.Sc(4), ctrlY - zr - fb.Sc(4), (zr * 2) + fb.Sc(8), (zr * 2) + fb.Sc(8), LiteAction.MapsZoomIn);
        }

        ctrlY += (zr * 2) + fb.Sc(10);
        fb.FillCircle(ccx, ctrlY, zr, FramebufferCanvas.Rgba(12, 16, 22, _zoom > 2 ? (Byte)200 : (Byte)110));
        fb.CircleOutline(ccx, ctrlY, zr, fb.Sc(1.3f), FramebufferCanvas.Rgba(255, 255, 255, 160));
        fb.DrawGlyphCentered(ccx, ctrlY, LumuiDesignTokens.Glyphs.Minus, fb.Sc(14), 3, _zoom > 2 ? FramebufferCanvas.Hex(0xFFFFFF) : FramebufferCanvas.Rgba(255, 255, 255, 110));
        if (_zoom > 2)
        {
            LiteUiPrimitives.AddHit(fb, hits, ccx - zr - fb.Sc(4), ctrlY - zr - fb.Sc(4), (zr * 2) + fb.Sc(8), (zr * 2) + fb.Sc(8), LiteAction.MapsZoomOut);
        }

        // Floating Jump-to-Current-Location (Crosshairs) pill directly below Zoom Out
        ctrlY += (zr * 2) + fb.Sc(12);
        Boolean locOn = _rt.Location.IsEnabled;
        Boolean locHot = locOn && (_lastLocation.HasFix || _pendingJumpToFix);
        fb.FillCircle(ccx, ctrlY, zr, locHot ? th.Accent : FramebufferCanvas.Rgba(12, 16, 22, locOn ? (Byte)200 : (Byte)135));
        fb.CircleOutline(ccx, ctrlY, zr, fb.Sc(1.3f), FramebufferCanvas.Rgba(255, 255, 255, locOn ? (Byte)185 : (Byte)100));
        fb.DrawGlyphCentered(ccx, ctrlY, LumuiDesignTokens.Glyphs.Crosshairs, fb.Sc(14), 3, locOn ? FramebufferCanvas.Hex(0xFFFFFF) : FramebufferCanvas.Rgba(255, 255, 255, 110));
        LiteUiPrimitives.AddHit(fb, hits, ccx - zr - fb.Sc(4), ctrlY - zr - fb.Sc(4), (zr * 2) + fb.Sc(8), (zr * 2) + fb.Sc(8), LiteAction.MapsCenterLocation);

        _floatCtrlBottomY = ctrlY + zr + fb.Sc(8);

        // Status / Loading / Offline Retry banner at top-left of map viewport
        Int32 inFlightCount;
        String tileErr;
        Int32 loadedTiles;
        lock (_tileLock)
        {
            inFlightCount = _inFlight.Count;
            tileErr = _lastTileError;
            loadedTiles = _loadedTileCount;
        }

        _bannerRightX = 0;
        _bannerBottomY = 0;
        String? bannerText = null;
        Boolean bannerClickableRetry = false;
        if (_statusExpireMs > Environment.TickCount64 && !String.IsNullOrEmpty(_statusText))
        {
            bannerText = LumuiLocale.T(_statusText);
        }
        else if (!String.IsNullOrEmpty(tileErr) && loadedTiles == 0)
        {
            bannerText = $"{LumuiLocale.T(tileErr)} · {LumuiLocale.T("Tap to retry")}";
            bannerClickableRetry = true;
        }
        else if (inFlightCount > 0 && loadedTiles == 0)
        {
            bannerText = LumuiLocale.T("Loading map...");
        }

        if (!String.IsNullOrEmpty(bannerText))
        {
            Int32 sy = _mapTopY + fb.Sc(10);
            Int32 sh = fb.Sc(30);
            Int32 maxBw = Math.Max(fb.Sc(120), _floatCtrlLeftX - fb.Sc(18));
            Int32 sw = Math.Min(maxBw, fb.MeasureText(bannerText, fb.Sc(11.5f), 1) + fb.Sc(22));
            fb.FillRect(fb.Sc(10), sy, sw, sh, FramebufferCanvas.Rgba(12, 16, 22, 220));
            fb.FillRect(fb.Sc(10), sy, fb.Sc(3), sh, bannerClickableRetry ? th.Danger : th.Accent);
            fb.DrawText(fb.Sc(20), sy + fb.Sc(20), bannerText, fb.Sc(11.5f), 1, FramebufferCanvas.Hex(0xFFFFFF), sw - fb.Sc(14));
            if (bannerClickableRetry)
            {
                _bannerRightX = fb.Sc(10) + sw + fb.Sc(6);
                _bannerBottomY = sy + sh + fb.Sc(6);
                LiteUiPrimitives.AddHit(fb, hits, fb.Sc(10), sy, sw, sh, LiteAction.MapsRetry);
            }
        }

        LumuiAppBarSpec spec = new(
            Actions:
            [
                new LumuiAppBarActionSpec("search", LumuiDesignTokens.Glyphs.Search, "Search"),
                new LumuiAppBarActionSpec("locate", LumuiDesignTokens.Glyphs.Crosshairs, "My location"),
                new LumuiAppBarActionSpec("zoom_in", LumuiDesignTokens.Glyphs.MagnifyingPlus, "Zoom in", Enabled: _zoom < 18),
                new LumuiAppBarActionSpec("places", LumuiDesignTokens.Glyphs.LocationDot, "Places")
            ],
            MenuItems:
            [
                new LumuiAppBarMenuItemSpec("zoom_out", "Zoom out", LumuiDesignTokens.Glyphs.MagnifyingMinus),
                new LumuiAppBarMenuItemSpec("pin", "Drop pin at map center", LumuiDesignTokens.Glyphs.Thumbtack),
                new LumuiAppBarMenuItemSpec("retry", "Reload map tiles", LumuiDesignTokens.Glyphs.Refresh),
                new LumuiAppBarMenuItemSpec("compass", _showCompass ? "Hide compass overlay" : "Show compass overlay", LumuiDesignTokens.Glyphs.Compass),
                new LumuiAppBarMenuItemSpec("clear_cache", "Clear offline tile cache", LumuiDesignTokens.Glyphs.Trash)
            ]);

        LumuiChrome.DrawAppBarFromSpec(
            fb, hits, th, navH, spec, _overflowOpen,
            id => id switch
            {
                "search" => (LiteAction.MapsOpenSearch, 0, null),
                "locate" => (LiteAction.MapsCenterLocation, 0, null),
                "zoom_in" => (LiteAction.MapsZoomIn, 0, null),
                "zoom_out" => (LiteAction.MapsZoomOut, 0, null),
                "places" => (LiteAction.MapsOpenPlaces, 0, null),
                "pin" => (LiteAction.MapsDropPin, 0, null),
                "retry" => (LiteAction.MapsRetry, 0, null),
                "compass" => (LiteAction.MapsToggleCompass, 0, null),
                "clear_cache" => (LiteAction.MapsClearCache, 0, null),
                _ => (LiteAction.None, 0, null)
            });
    }

    private void RenderSlippyTileViewport(FramebufferCanvas fb, LiteTheme th, Int32 vx, Int32 vy, Int32 vw, Int32 vh)
    {
        fb.SetClip(vx, vy, vx + vw, vy + vh);
        fb.FillRect(vx, vy, vw, vh, FramebufferCanvas.Hex(0xE8E5DC));

        Int32 n = 1 << _zoom;
        Double centerTileX = LonToTileX(_centerLon, _zoom);
        Double centerTileY = LatToTileY(_centerLat, _zoom);

        Int32 halfW = vw / 2;
        Int32 halfH = vh / 2;
        Double centerWorldX = centerTileX * _tileRenderPx;
        Double centerWorldY = centerTileY * _tileRenderPx;

        Int32 minTx = (Int32)Math.Floor((centerWorldX - halfW) / _tileRenderPx);
        Int32 maxTx = (Int32)Math.Floor((centerWorldX + halfW) / _tileRenderPx);
        Int32 minTy = Math.Max(0, (Int32)Math.Floor((centerWorldY - halfH) / _tileRenderPx));
        Int32 maxTy = Math.Min(n - 1, (Int32)Math.Floor((centerWorldY + halfH) / _tileRenderPx));

        for (Int32 ty = minTy; ty <= maxTy; ty++)
        {
            for (Int32 tx = minTx; tx <= maxTx; tx++)
            {
                Int32 wrappedX = ((tx % n) + n) % n;
                Int32 drawX = vx + halfW + (Int32)Math.Round((tx * _tileRenderPx) - centerWorldX);
                Int32 drawY = vy + halfH + (Int32)Math.Round((ty * _tileRenderPx) - centerWorldY);

                RgbaImage? tile = GetOrRequestTile(_zoom, wrappedX, ty, _tileRenderPx);
                if (tile is not null)
                {
                    fb.BlitOpaque(tile, drawX, drawY);
                }
                else
                {
                    fb.FillRect(drawX, drawY, _tileRenderPx, _tileRenderPx, FramebufferCanvas.Hex(0xEAE6DC));
                    fb.StrokeRect(drawX, drawY, _tileRenderPx, _tileRenderPx, 1, FramebufferCanvas.Hex(0xDFDACD));
                }
            }
        }

        // Render live GNSS / Location dot when a fix is active
        if (_lastLocation.HasFix)
        {
            Double lx = vx + halfW + ((LonToTileX(_lastLocation.Longitude, _zoom) * _tileRenderPx) - centerWorldX);
            Double ly = vy + halfH + ((LatToTileY(_lastLocation.Latitude, _zoom) * _tileRenderPx) - centerWorldY);
            if (lx >= vx - 40 && lx <= vx + vw + 40 && ly >= vy - 40 && ly <= vy + vh + 40)
            {
                Int32 ilx = (Int32)Math.Round(lx);
                Int32 ily = (Int32)Math.Round(ly);
                fb.FillCircle(ilx, ily, fb.Sc(16), FramebufferCanvas.Rgba(31, 154, 217, 58));
                fb.CircleOutline(ilx, ily, fb.Sc(16), fb.Sc(1.2f), FramebufferCanvas.Rgba(31, 154, 217, 160));
                fb.FillCircle(ilx, ily, fb.Sc(7), FramebufferCanvas.Hex(0x1F9AD9));
                fb.CircleOutline(ilx, ily, fb.Sc(7), fb.Sc(2.0f), FramebufferCanvas.Hex(0xFFFFFF));
            }
        }

        // Render saved pins that fall inside current viewport
        for (Int32 i = 0; i < _pins.Count; i++)
        {
            MapPlacePin pin = _pins[i];
            Double px = vx + halfW + ((LonToTileX(pin.Longitude, _zoom) * _tileRenderPx) - centerWorldX);
            Double py = vy + halfH + ((LatToTileY(pin.Latitude, _zoom) * _tileRenderPx) - centerWorldY);
            if (px < vx - 40 || px > vx + vw + 40 || py < vy - 40 || py > vy + vh + 40) continue;

            Int32 ipx = (Int32)Math.Round(px);
            Int32 ipy = (Int32)Math.Round(py);
            Boolean isAct = pin.Id.Equals(_activePinId, StringComparison.Ordinal);
            Int32 r = fb.Sc(isAct ? 11 : 8);
            fb.FillCircle(ipx, ipy, r, th.Accent);
            fb.CircleOutline(ipx, ipy, r, fb.Sc(2.0f), FramebufferCanvas.Hex(0xFFFFFF));

            if (isAct)
            {
                Int32 lw = fb.MeasureText(pin.Name, fb.Sc(11), 1) + fb.Sc(14);
                Int32 lx = Math.Clamp(ipx - (lw / 2), vx + fb.Sc(8), vx + vw - lw - fb.Sc(8));
                Int32 ly = ipy - r - fb.Sc(26);
                fb.FillRect(lx, ly, lw, fb.Sc(22), FramebufferCanvas.Rgba(12, 16, 22, 215));
                fb.DrawText(lx + fb.Sc(7), ly + fb.Sc(15), pin.Name, fb.Sc(11), 1, FramebufferCanvas.Hex(0xFFFFFF), lw - fb.Sc(10));
            }
        }

        // Subtle center crosshair for dropping pins
        Int32 midX = vx + halfW;
        Int32 midY = vy + halfH;
        Int32 arm = fb.Sc(8);
        fb.FillRect(midX - arm, midY, (arm * 2) + 1, 2, FramebufferCanvas.Rgba(20, 24, 32, 140));
        fb.FillRect(midX, midY - arm, 2, (arm * 2) + 1, FramebufferCanvas.Rgba(20, 24, 32, 140));

        fb.ResetClip();
    }

    private void RenderSearchOverlay(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH, Int32 pad, Int32 fw)
    {
        Int32 y = LumuiChrome.DrawPageHeader(fb, hits, th, barH, "MAPS", "Search places", navAction: LiteAction.MapsCloseOverlay, navGlyph: LumuiDesignTokens.Glyphs.Close);

        Int32 searchH = fb.Sc(46);
        fb.FillRect(pad, y, fw - fb.Sc(54), searchH, th.Surface);
        fb.StrokeRect(pad, y, fw - fb.Sc(54), searchH, fb.Sc(_searchKeyboardOpen ? 1.6f : 1.0f), _searchKeyboardOpen ? th.Accent : th.Hairline);
        String shown = String.IsNullOrEmpty(_searchQuery)
            ? (_searchKeyboardOpen ? "|" : LumuiLocale.T("City, street, or landmark..."))
            : (_searchKeyboardOpen ? $"{_searchQuery}|" : _searchQuery);
        fb.DrawText(pad + fb.Sc(12), y + fb.Sc(29), shown, fb.Sc(14), 0, String.IsNullOrEmpty(_searchQuery) && !_searchKeyboardOpen ? th.Ink2 : th.Ink, fw - fb.Sc(78));
        LiteUiPrimitives.AddHit(fb, hits, pad, y, fw - fb.Sc(54), searchH, LiteAction.MapsFocusSearch);
        LiteUiPrimitives.DrawIconButton(fb, hits, pad + fw - fb.Sc(46), y, fb.Sc(46), searchH, th.Surface2, th.Hairline, th.Ink, LumuiDesignTokens.Glyphs.Search, fb.Sc(15), 3, LiteAction.MapsSubmitSearch);
        y += searchH + fb.Sc(12);

        Int32 kbH = _searchKeyboardOpen ? LiteUiPrimitives.KeyboardHeight(fb, showSuggestions: false) : 0;
        Int32 bottomY = fb.Height - navH - (_searchKeyboardOpen ? kbH : LumuiChrome.AppBarHeight(fb));

        if (_isSearching)
        {
            fb.DrawText(pad, y + fb.Sc(18), LumuiLocale.T("Searching places..."), fb.Sc(13), 0, th.Ink2, fw);
        }
        else if (_searchResults.Count == 0)
        {
            String msg = !String.IsNullOrEmpty(_searchError)
                ? LumuiLocale.T(_searchError)
                : LumuiLocale.T("Type a location and press Enter to search.");
            fb.DrawText(pad, y + fb.Sc(18), msg, fb.Sc(12.5f), 0, !String.IsNullOrEmpty(_searchError) ? th.Danger : th.Ink2, fw);
        }
        else
        {
            for (Int32 i = 0; i < _searchResults.Count && y + fb.Sc(54) < bottomY; i++)
            {
                MapPlacePin p = _searchResults[i];
                fb.FillRect(pad, y, fw, fb.Sc(54), th.Surface);
                fb.DrawGlyphCentered(pad + fb.Sc(20), y + fb.Sc(27), LumuiDesignTokens.Glyphs.LocationDot, fb.Sc(15), 3, th.InkAccent);
                fb.DrawText(pad + fb.Sc(42), y + fb.Sc(24), p.Name, fb.Sc(14.5f), 1, th.Ink, fw - fb.Sc(52));
                fb.DrawText(pad + fb.Sc(42), y + fb.Sc(43), p.Detail, fb.Sc(11), 0, th.Ink2, fw - fb.Sc(52));
                LiteUiPrimitives.AddHit(fb, hits, pad, y, fw, fb.Sc(54), LiteAction.MapsPickResult, i);
                y += fb.Sc(60);
            }
        }

        if (_searchKeyboardOpen)
        {
            LiteUiPrimitives.DrawWp75Keyboard(fb, hits, th, fb.Height - navH - kbH, _rt.Display.KeyboardLayer, LiteUiPrimitives.LangNames[_rt.Display.LanguageIndex], suggestions: null, kbState: _rt.Display.KeyboardInteraction);
        }
        else
        {
            LumuiAppBarSpec spec = new(Actions: [new LumuiAppBarActionSpec("done", LumuiDesignTokens.Glyphs.Check, "Done")]);
            LumuiChrome.DrawAppBarFromSpec(fb, hits, th, navH, spec, overflowOpen: false, id => id == "done" ? (LiteAction.MapsCloseOverlay, 0, null) : (LiteAction.None, 0, null));
        }
    }

    private void RenderPlacesOverlay(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH, Int32 pad, Int32 fw)
    {
        Int32 y = LumuiChrome.DrawPageHeader(fb, hits, th, barH, "MAPS", "Saved places", navAction: LiteAction.MapsCloseOverlay, navGlyph: LumuiDesignTokens.Glyphs.Close);
        Int32 bottomY = fb.Height - navH - LumuiChrome.AppBarHeight(fb);

        if (_pins.Count == 0)
        {
            fb.DrawText(pad, y + fb.Sc(24), LumuiLocale.T("No saved places yet. Search or drop a pin from the map menu."), fb.Sc(13), 0, th.Ink2, fw);
        }
        else
        {
            for (Int32 i = 0; i < _pins.Count && y + fb.Sc(56) < bottomY; i++)
            {
                MapPlacePin p = _pins[i];
                fb.FillRect(pad, y, fw, fb.Sc(56), th.Surface);
                fb.DrawGlyphCentered(pad + fb.Sc(20), y + fb.Sc(28), LumuiDesignTokens.Glyphs.LocationDot, fb.Sc(15), 3, th.InkAccent);
                fb.DrawText(pad + fb.Sc(42), y + fb.Sc(25), p.Name, fb.Sc(14.5f), 1, th.Ink, fw - fb.Sc(96));
                fb.DrawText(pad + fb.Sc(42), y + fb.Sc(44), p.Detail, fb.Sc(11), 0, th.Ink2, fw - fb.Sc(96));
                LiteUiPrimitives.AddHit(fb, hits, pad, y, fw - fb.Sc(48), fb.Sc(56), LiteAction.MapsSelectPin, i);

                fb.DrawGlyphCentered(pad + fw - fb.Sc(24), y + fb.Sc(28), LumuiDesignTokens.Glyphs.Trash, fb.Sc(14), 3, th.Ink2);
                LiteUiPrimitives.AddHit(fb, hits, pad + fw - fb.Sc(46), y, fb.Sc(46), fb.Sc(56), LiteAction.MapsDeletePin, i);
                y += fb.Sc(62);
            }
        }

        LumuiAppBarSpec spec = new(
            Actions:
            [
                new LumuiAppBarActionSpec("pin", LumuiDesignTokens.Glyphs.Thumbtack, "Drop pin"),
                new LumuiAppBarActionSpec("done", LumuiDesignTokens.Glyphs.Check, "Done")
            ]);
        LumuiChrome.DrawAppBarFromSpec(fb, hits, th, navH, spec, overflowOpen: false, id => id switch
        {
            "pin" => (LiteAction.MapsDropPin, 0, null),
            "done" => (LiteAction.MapsCloseOverlay, 0, null),
            _ => (LiteAction.None, 0, null)
        });
    }

    private RgbaImage? GetOrRequestTile(Int32 z, Int32 x, Int32 y, Int32 tilePx)
    {
        String key = $"{z}_{x}_{y}_{tilePx}";
        Int64 nowMs = Environment.TickCount64;
        lock (_tileLock)
        {
            if (_tileRam.TryGetValue(key, out RgbaImage? hit))
            {
                return hit;
            }

            if (_inFlight.Contains(key))
            {
                return null;
            }

            if (_retryAfterMs.TryGetValue(key, out Int64 retryAt) && nowMs < retryAt)
            {
                return null;
            }

            _inFlight.Add(key);
        }

        _ = Task.Run(async () =>
        {
            String? failReason = null;
            try
            {
                String diskPath = Path.Combine(TileCacheDir, $"{z}_{x}_{y}.png");
                RgbaImage? decoded = null;
                if (File.Exists(diskPath))
                {
                    decoded = FramebufferCanvas.LoadPngScaled(diskPath, tilePx, tilePx, uniformFill: true);
                }

                if (decoded is null && !_disposed)
                {
                    await TileNetSlots.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        String url = $"https://tile.openstreetmap.org/{z}/{x}/{y}.png";
                        using HttpResponseMessage resp = await SharedHttp.GetAsync(url).ConfigureAwait(false);
                        if (resp.IsSuccessStatusCode)
                        {
                            Byte[] bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                            decoded = FramebufferCanvas.DecodePngBytesScaled(bytes, tilePx, tilePx, uniformFill: true);
                            if (decoded is not null)
                            {
                                try
                                {
                                    Directory.CreateDirectory(TileCacheDir);
                                    File.WriteAllBytes(diskPath, bytes);
                                }
                                catch { }
                            }
                            else
                            {
                                failReason = "Tile PNG decode failed";
                            }
                        }
                        else
                        {
                            failReason = $"Map server HTTP {(Int32)resp.StatusCode}";
                        }
                    }
                    finally
                    {
                        TileNetSlots.Release();
                    }
                }

                lock (_tileLock)
                {
                    _inFlight.Remove(key);
                    if (decoded is not null)
                    {
                        _retryAfterMs.Remove(key);
                        _lastTileError = String.Empty;
                        _loadedTileCount++;
                        _tileRam[key] = decoded;
                        _tileLru.AddFirst(key);
                        while (_tileLru.Count > MaxRamTiles && _tileLru.Last is not null)
                        {
                            String evict = _tileLru.Last.Value;
                            _tileLru.RemoveLast();
                            _tileRam.Remove(evict);
                        }

                        _dirty = true;
                    }
                    else
                    {
                        _retryAfterMs[key] = Environment.TickCount64 + 8000;
                        if (!String.IsNullOrEmpty(failReason))
                        {
                            _lastTileError = failReason;
                        }

                        _dirty = true;
                    }
                }
            }
            catch (Exception ex)
            {
                String shortErr = ex.InnerException is not null
                    ? ex.InnerException.Message
                    : ex.Message;
                if (shortErr.Contains("Name or service not known", StringComparison.OrdinalIgnoreCase) ||
                    shortErr.Contains("Temporary failure", StringComparison.OrdinalIgnoreCase) ||
                    shortErr.Contains("No such host", StringComparison.OrdinalIgnoreCase) ||
                    shortErr.Contains("Network is unreachable", StringComparison.OrdinalIgnoreCase))
                {
                    shortErr = "Offline — connect Wi-Fi";
                }
                else if (shortErr.Length > 34)
                {
                    shortErr = shortErr[..34].Trim();
                }

                lock (_tileLock)
                {
                    _inFlight.Remove(key);
                    _retryAfterMs[key] = Environment.TickCount64 + 8000;
                    _lastTileError = shortErr;
                    _dirty = true;
                }
            }
        });

        return null;
    }

    private void TriggerPlaceSearch(String query)
    {
        String q = query.Trim();
        if (q.Length < 2) return;
        _isSearching = true;
        _searchError = String.Empty;
        _searchResults.Clear();
        _dirty = true;

        _ = Task.Run(async () =>
        {
            List<MapPlacePin> found = [];
            String err = String.Empty;
            try
            {
                String url = $"https://nominatim.openstreetmap.org/search?format=json&limit=6&q={Uri.EscapeDataString(q)}";
                using HttpResponseMessage resp = await SharedHttp.GetAsync(url).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                String json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    Int32 idx = 0;
                    foreach (JsonElement item in doc.RootElement.EnumerateArray())
                    {
                        String disp = item.TryGetProperty("display_name", out JsonElement dn) ? (dn.GetString() ?? String.Empty) : String.Empty;
                        String latS = item.TryGetProperty("lat", out JsonElement la) ? (la.GetString() ?? String.Empty) : String.Empty;
                        String lonS = item.TryGetProperty("lon", out JsonElement lo) ? (lo.GetString() ?? String.Empty) : String.Empty;
                        if (Double.TryParse(latS, NumberStyles.Float, CultureInfo.InvariantCulture, out Double lat) &&
                            Double.TryParse(lonS, NumberStyles.Float, CultureInfo.InvariantCulture, out Double lon) &&
                            !String.IsNullOrWhiteSpace(disp))
                        {
                            Int32 comma = disp.IndexOf(',');
                            String title = comma > 0 ? disp[..comma].Trim() : disp;
                            String detail = comma > 0 ? disp[(comma + 1)..].Trim() : $"{lat:F4}, {lon:F4}";
                            found.Add(new MapPlacePin($"osm_{idx++}_{DateTime.UtcNow.Ticks}", title, detail, lat, lon));
                        }
                    }
                }

                if (found.Count == 0)
                {
                    err = "No matching places found.";
                }
            }
            catch
            {
                err = "Search unavailable — check Wi-Fi connection.";
            }

            _searchResults.Clear();
            _searchResults.AddRange(found);
            _searchError = err;
            _isSearching = false;
            _dirty = true;
        });
    }

    private void ClearTileCache()
    {
        lock (_tileLock)
        {
            _tileRam.Clear();
            _tileLru.Clear();
            _retryAfterMs.Clear();
            _lastTileError = String.Empty;
            _loadedTileCount = 0;
        }

        try
        {
            if (Directory.Exists(TileCacheDir))
            {
                Directory.Delete(TileCacheDir, recursive: true);
            }
        }
        catch { }
    }

    private void LoadPins()
    {
        _pins.Clear();
        try
        {
            if (File.Exists(PinsStorePath))
            {
                String[] lines = File.ReadAllLines(PinsStorePath, Encoding.UTF8);
                for (Int32 i = 0; i < lines.Length; i++)
                {
                    String[] p = lines[i].Split('|');
                    if (p.Length < 5) continue;
                    if (Double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out Double lat) &&
                        Double.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out Double lon))
                    {
                        _pins.Add(new MapPlacePin(p[0].Trim(), p[1].Trim(), p[2].Trim(), lat, lon));
                    }
                }
            }
        }
        catch { }

        if (_pins.Count == 0)
        {
            _pins.Add(new MapPlacePin("def_ams", "Amsterdam", "Netherlands", 52.3676, 4.9041));
            _pins.Add(new MapPlacePin("def_hel", "Espoo (Nokia Campus)", "Finland", 60.2241, 24.7583));
        }
    }

    private void SavePins()
    {
        try
        {
            Directory.CreateDirectory("/data/lumos");
            StringBuilder sb = new();
            for (Int32 i = 0; i < _pins.Count; i++)
            {
                MapPlacePin p = _pins[i];
                sb.Append(p.Id).Append('|')
                  .Append(p.Name.Replace('|', ' ')).Append('|')
                  .Append(p.Detail.Replace('|', ' ')).Append('|')
                  .Append(p.Latitude.ToString("F5", CultureInfo.InvariantCulture)).Append('|')
                  .Append(p.Longitude.ToString("F5", CultureInfo.InvariantCulture)).Append('\n');
            }

            File.WriteAllText(PinsStorePath, sb.ToString(), new UTF8Encoding(false));
        }
        catch { }
    }

    private void ShowStatus(String text)
    {
        _statusText = text;
        _statusExpireMs = Environment.TickCount64 + 2400;
    }

    internal static (Int32 WidthPx, String Label) ComputeMetricScaleBar(Double metersPerPx, Int32 minPx, Int32 maxPx)
    {
        if (metersPerPx <= 0.0) return (minPx, "100 m");
        Double[] steps = [10, 20, 50, 100, 200, 500, 1000, 2000, 5000, 10000, 20000, 50000, 100000, 200000, 500000, 1000000, 2000000];
        Double chosen = steps[0];
        for (Int32 i = 0; i < steps.Length; i++)
        {
            Double px = steps[i] / metersPerPx;
            if (px >= minPx && px <= maxPx)
            {
                chosen = steps[i];
                break;
            }

            if (px < maxPx)
            {
                chosen = steps[i];
            }
        }

        Int32 barPx = Math.Clamp((Int32)Math.Round(chosen / metersPerPx), minPx, maxPx);
        String label = chosen >= 1000.0
            ? $"{(Int32)Math.Round(chosen / 1000.0)} km"
            : $"{(Int32)Math.Round(chosen)} m";
        return (barPx, label);
    }

    internal static Double LonToTileX(Double lon, Int32 z) => ((lon + 180.0) / 360.0) * (1 << z);

    internal static Double LatToTileY(Double lat, Int32 z)
    {
        Double rad = Math.Clamp(lat, -85.0511, 85.0511) * (Math.PI / 180.0);
        return (1.0 - (Math.Log(Math.Tan(rad) + (1.0 / Math.Cos(rad))) / Math.PI)) / 2.0 * (1 << z);
    }

    internal static Double TileXToLon(Double x, Int32 z) => ((x / (1 << z)) * 360.0) - 180.0;

    internal static Double TileYToLat(Double y, Int32 z)
    {
        Double n = Math.PI - ((2.0 * Math.PI * y) / (1 << z));
        return (180.0 / Math.PI) * Math.Atan(0.5 * (Math.Exp(n) - Math.Exp(-n)));
    }

    private static HttpClient CreateHttpClient()
    {
        SocketsHttpHandler handler = LumosNetHttp.CreateHandler(TimeSpan.FromSeconds(8));
        HttpClient hc = new(handler) { Timeout = TimeSpan.FromSeconds(12) };
        hc.DefaultRequestHeaders.UserAgent.ParseAdd("LUMOS-OS/1.0 (+https://lumosopensource.com)");
        return hc;
    }

    public void Dispose()
    {
        _disposed = true;
    }
}
