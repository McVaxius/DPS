using AethertekUI.Dalamud;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;

namespace DPS.Windows;

internal sealed class DpsFonts : IDisposable
{
    private readonly IFontAtlas atlas;
    private readonly Dictionary<UiFontRole, IFontHandle> handles = [];
    private int generation;

    internal int Count => handles.Count;
    internal int Generation => System.Threading.Volatile.Read(ref generation);
    internal bool Ready => handles.Values.All(handle => handle.Available && handle.LoadException is null);
    internal Exception? LoadException => handles.Values.FirstOrDefault(handle => handle.LoadException is not null)?.LoadException;

    internal DpsFonts(IFontAtlas atlas, ushort[] ranges, string language, string assetRoot, bool compact, Action<string>? report)
    {
        this.atlas = atlas;
        this.report = report;
        var glyphCount = 0;
        for (var index = 0; index + 1 < ranges.Length; index += 2)
            glyphCount += ranges[index + 1] - ranges[index] + 1;
        var pageSize = glyphCount > 1000 ? 2048 : 1024;
        atlas.BuildStepChange += OnBuildStep;
        try
        {
            AddRole(UiFontRole.Body, MaterialFontWeight.Regular);
            AddRole(UiFontRole.BodyStrong, MaterialFontWeight.Semibold);
            AddRole(UiFontRole.PluginName, MaterialFontWeight.Semibold);
            AddRole(UiFontRole.Action, MaterialFontWeight.Semibold);
            AddRole(compact ? UiFontRole.CompactTitle : UiFontRole.Title, MaterialFontWeight.Bold);
        }
        catch
        {
            Dispose();
            throw;
        }

        void AddRole(UiFontRole role, MaterialFontWeight weight)
        {
            var handle = MaterialFontAtlas.CreateFont(atlas, weight, DpsPresentation.AtlasHeight(role), ranges,
                language, assetRoot, pageSize, includeHostLanguage: false);
            handles.Add(role, handle);
            handle.ImFontChanged += FontChanged;
        }
    }

    private readonly Action<string>? report;

    private void OnBuildStep(IFontAtlasBuildToolkit toolkit)
    {
        if (toolkit.BuildStep != FontAtlasBuildStep.PostBuild)
            return;
        try
        {
            if (report is not null)
                report(MaterialUiResourceDiagnostics.DescribeAtlas(toolkit, Plugin.TextureProvider, Count));
        }
        finally
        {
            MaterialFontAtlas.ReleaseRasterizedInputs(toolkit);
        }
    }

    private void FontChanged(IFontHandle handle, ILockedImFont font) => System.Threading.Interlocked.Increment(ref generation);

    internal unsafe void CheckGlyphs(IEnumerable<string> strings)
    {
        foreach (var (role, handle) in handles)
        {
            using var font = handle.Lock();
            foreach (var text in strings)
                foreach (var character in text.Where(c => !char.IsControl(c)))
                    if (ImGui.FindGlyphNoFallback(font.ImFont, character).Handle == null)
                        throw new InvalidOperationException($"Required UI glyph missing: U+{(int)character:X4} in {role}");
        }
    }

    internal IDisposable Push(UiFontRole role)
    {
        var handle = handles[role];
        if (!handle.Available || handle.LoadException is not null)
            throw new InvalidOperationException("DPS fonts are not ready.", handle.LoadException);
        return handle.Push();
    }

    public void Dispose()
    {
        atlas.BuildStepChange -= OnBuildStep;
        foreach (var handle in handles.Values)
        {
            handle.ImFontChanged -= FontChanged;
            handle.Dispose();
        }
        atlas.Dispose();
    }
}
