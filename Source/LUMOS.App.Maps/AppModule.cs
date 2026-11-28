using LUMOS.Sdk;
using LUMOS.UI;
using LUMOS.Core;

namespace LUMOS.App.Maps;

public static class AppModule
{
    public static readonly LumosAppManifest Manifest = new(
        Id: "maps",
        DisplayName: "Maps",
        Version: "1.0.0",
        Category: "Navigation",
        BrandHex: "#1E6E4E",
        IconGlyph: LumuiDesignTokens.Glyphs.Map,
        RequiredPermissions: [LumosPermission.HardwareNetwork, LumosPermission.StorageFiles]);

    public static void Register() =>
        LumosAppRegistry.Register(Manifest, static (ctx, subArg) => new MapsLumosApp(ctx));

    private sealed class MapsLumosApp(ILumosAppContext ctx) : ILumosApp
    {
        private readonly LumosMapsApp _inner = new LumosMapsApp(ctx);

        public String AppId => Manifest.Id;
        public LumosAppManifest Manifest => AppModule.Manifest;
        public Boolean IsCapturingDrag => _inner.IsCapturingDrag;
        public Boolean PreferDarkStatusBar => false;
        public Boolean NeedsPeriodicTick => _inner.NeedsPeriodicTick;
        public Boolean ConsumeAsyncDirty() => _inner.ConsumeDirty();
        public void Render(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH) => _inner.Render(fb, hits, th, barH, navH);
        public Boolean HandleAction(HitBox hit, Int32 tapX = 0, Int32 tapY = 0) => _inner.HandleAction(hit.Action, hit.Param, hit.StrParam);
        public Boolean OnHardwareBack() => _inner.OnHardwareBack();
        public void OnVerticalScroll(Int32 deltaY) { }
        public void OnHorizontalScroll(Int32 deltaX) {  }
        public Boolean TryBeginPointerDown(Int32 x, Int32 y) => _inner.TryBeginPointerDown(x, y);
        public Boolean TryDragMove(Int32 x, Int32 y, Int32 dx, Int32 dy) => _inner.TryDragMove(x, y, dx, dy);
        public Boolean TryDragEnd(Int32 x, Int32 y) => _inner.TryDragEnd(x, y);
        public Boolean TryHandleLongPress(Int32 x, Int32 y) => false;
        public void OnHardwareCameraFocus() {  }
        public void OnHardwareCameraShutter() {  }
        public String? DumpDiagnosticSummary() => null;
        public void Tick() { _inner.Tick(); }
        public void Dispose() { _inner.Dispose(); }
    }
}
