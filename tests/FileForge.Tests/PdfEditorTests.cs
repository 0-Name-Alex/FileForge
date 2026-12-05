using System.Text.Json;
using FileForge.Core.Converters;
using FileForge.Core.Models;
using FileForge.Core.Services;

namespace FileForge.Tests;

public sealed class PdfEditorTests : IDisposable
{
    private readonly TempWorkspace _ws = new();

    [Fact]
    public void FindScriptPath_LocatesConverterCliPy()
    {
        var path = PdfToolsConverter.FindScriptPath();
        Assert.True(File.Exists(path), $"Expected converter_cli.py at '{path}'.");
        var content = File.ReadAllText(path);
        Assert.Contains("pdf-info", content);
        Assert.Contains("pdf-render", content);
        Assert.Contains("pdf-apply-edits", content);
    }

    [Fact]
    public void PdfEditItem_Clone_DeepCopiesPointsAndProperties()
    {
        var original = new PdfEditItem
        {
            Type = "ink",
            Nx = 0.1,
            Ny = 0.2,
            Nw = 0.3,
            Nh = 0.4,
            Text = "Signed",
            FontSize = 14,
            Color = "#1D4ED8",
            Fill = "#FACC15",
            Opacity = 0.5,
            StrokeWidth = 3.0,
            ImagePath = "sig.png",
            Points = [[0.1, 0.2], [0.25, 0.35]]
        };

        var copy = original.Clone();
        copy.Points![0][0] = 0.99;
        copy.Text = "Modified";

        Assert.Equal(original.Id, copy.Id);
        Assert.Equal("Signed", original.Text);
        Assert.Equal(0.1, original.Points![0][0]);
        Assert.Equal(0.99, copy.Points![0][0]);
        Assert.Equal("#1D4ED8", copy.Color);
        Assert.Equal("sig.png", copy.ImagePath);
    }

    [Fact]
    public void PdfEditManifest_SerializesExpectedKeysForPythonWorker()
    {
        var manifest = new PdfEditManifest
        {
            Pages =
            [
                new PdfPageManifest
                {
                    SourcePage = 0,
                    RotateDelta = 90,
                    Edits =
                    [
                        new PdfEditItem { Type = "whiteout", Nx = 0.1, Ny = 0.2, Nw = 0.3, Nh = 0.04 },
                        new PdfEditItem { Type = "text", Nx = 0.1, Ny = 0.2, Nw = 0.3, Nh = 0.04, Text = "Updated", FontSize = 12 }
                    ]
                }
            ]
        };

        var json = JsonSerializer.Serialize(manifest);

        Assert.Contains("\"sourcePage\":0", json);
        Assert.Contains("\"rotateDelta\":90", json);
        Assert.Contains("\"fontSize\":12", json);
        Assert.Contains("\"whiteout\"", json);
        Assert.Contains("\"Updated\"", json);
    }

    [Fact]
    public async Task PdfEditorService_MissingSourceFile_ThrowsFileNotFound()
    {
        var svc = new PdfEditorService();
        var missing = _ws.PathFor("missing.pdf");
        await Assert.ThrowsAsync<FileNotFoundException>(() => svc.LoadDocumentAsync(missing, _ws.PathFor("thumbs")));
    }

    public void Dispose() => _ws.Dispose();
}
