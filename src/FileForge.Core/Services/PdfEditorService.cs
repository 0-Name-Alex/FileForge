using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FileForge.Core.Converters;
using FileForge.Core.Models;

namespace FileForge.Core.Services;

/// <summary>
/// Lazy-invokes the Python PDFium/pypdf worker to inspect PDF pages, render page previews + text hitboxes,
/// and commit vector/image annotations cleanly without retaining background RAM.
/// </summary>
public sealed class PdfEditorService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<PdfDocumentInfo> LoadDocumentAsync(string pdfPath, string thumbDir, CancellationToken ct = default)
    {
        if (!File.Exists(pdfPath))
            throw new FileNotFoundException($"Source PDF file not found: '{pdfPath}'.", pdfPath);
        var args = $"--action pdf-info --source \"{pdfPath}\" --target \"{thumbDir}\"";
        var stdout = await RunWorkerAsync(args, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<PdfDocumentInfo>(stdout, JsonOpts)
               ?? throw new InvalidDataException("Invalid PDF info response from worker.");
    }

    public async Task<(PdfRenderInfo Render, List<PdfTextHit> TextHits)> RenderPageAsync(
        string pdfPath,
        int pageIndex,
        string pngPath,
        string textJsonPath,
        double scale = 2.0,
        int rotateCw = 0,
        CancellationToken ct = default)
    {
        if (!File.Exists(pdfPath))
            throw new FileNotFoundException($"Source PDF file not found: '{pdfPath}'.", pdfPath);
        var args = $"--action pdf-render --source \"{pdfPath}\" --page {pageIndex} --target \"{pngPath}\" --text-out \"{textJsonPath}\" --scale {scale.ToString(System.Globalization.CultureInfo.InvariantCulture)} --rotate {rotateCw}";
        var stdout = await RunWorkerAsync(args, ct).ConfigureAwait(false);
        var render = JsonSerializer.Deserialize<PdfRenderInfo>(stdout, JsonOpts)
                     ?? throw new InvalidDataException("Invalid render metadata from worker.");

        var hits = new List<PdfTextHit>();
        if (File.Exists(textJsonPath))
        {
            var txtJson = await File.ReadAllTextAsync(textJsonPath, ct).ConfigureAwait(false);
            hits = JsonSerializer.Deserialize<List<PdfTextHit>>(txtJson, JsonOpts) ?? [];
        }

        return (render, hits);
    }

    public async Task ApplyEditsAndSaveAsync(
        string sourcePdfPath,
        string targetPdfPath,
        PdfEditManifest manifest,
        string tempManifestPath,
        CancellationToken ct = default)
    {
        if (!File.Exists(sourcePdfPath))
            throw new FileNotFoundException($"Source PDF file not found: '{sourcePdfPath}'.", sourcePdfPath);
        var json = JsonSerializer.Serialize(manifest, JsonOpts);
        await File.WriteAllTextAsync(tempManifestPath, json, Encoding.UTF8, ct).ConfigureAwait(false);

        var args = $"--action pdf-apply-edits --source \"{sourcePdfPath}\" --target \"{targetPdfPath}\" --edits-json \"{tempManifestPath}\"";
        await RunWorkerAsync(args, ct).ConfigureAwait(false);
    }

    private static async Task<string> RunWorkerAsync(string cliArgs, CancellationToken ct)
    {
        var scriptPath = PdfToolsConverter.FindScriptPath();
        if (!File.Exists(scriptPath))
        {
            throw new FileNotFoundException($"Python bridge script not found at '{scriptPath}'.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = "py",
            Arguments = $"-3.14 \"{scriptPath}\" {cliArgs}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        await process.WaitForExitAsync(ct).ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            var err = stderr.ToString().Trim();
            throw new InvalidOperationException(string.IsNullOrEmpty(err)
                ? $"PDF worker exited with code {process.ExitCode}."
                : err);
        }

        return stdout.ToString().Trim();
    }
}
