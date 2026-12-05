using System.Text.Json.Serialization;

namespace FileForge.Core.Models;

public sealed record PdfDocumentInfo(
    [property: JsonPropertyName("pageCount")] int PageCount,
    [property: JsonPropertyName("pages")] List<PdfPageInfo> Pages);

public sealed record PdfPageInfo(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("widthPt")] double WidthPt,
    [property: JsonPropertyName("heightPt")] double HeightPt,
    [property: JsonPropertyName("thumbPath")] string ThumbPath);

public sealed record PdfRenderInfo(
    [property: JsonPropertyName("page")] int Page,
    [property: JsonPropertyName("widthPt")] double WidthPt,
    [property: JsonPropertyName("heightPt")] double HeightPt,
    [property: JsonPropertyName("imagePath")] string ImagePath,
    [property: JsonPropertyName("textCount")] int TextCount);

public sealed record PdfTextHit(
    [property: JsonPropertyName("nx")] double Nx,
    [property: JsonPropertyName("ny")] double Ny,
    [property: JsonPropertyName("nw")] double Nw,
    [property: JsonPropertyName("nh")] double Nh,
    [property: JsonPropertyName("fontSize")] double FontSize,
    [property: JsonPropertyName("text")] string Text);

public sealed class PdfEditItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    [JsonPropertyName("type")]
    public string Type { get; set; } = "text";

    [JsonPropertyName("nx")]
    public double Nx { get; set; }

    [JsonPropertyName("ny")]
    public double Ny { get; set; }

    [JsonPropertyName("nw")]
    public double Nw { get; set; }

    [JsonPropertyName("nh")]
    public double Nh { get; set; }

    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("fontSize")]
    public double FontSize { get; set; } = 14;

    [JsonPropertyName("fontFamily")]
    public string FontFamily { get; set; } = "Helvetica";

    [JsonPropertyName("bold")]
    public bool Bold { get; set; }

    [JsonPropertyName("italic")]
    public bool Italic { get; set; }

    [JsonPropertyName("color")]
    public string Color { get; set; } = "#111827";

    [JsonPropertyName("fill")]
    public string? Fill { get; set; }

    [JsonPropertyName("opacity")]
    public double Opacity { get; set; } = 0.36;

    [JsonPropertyName("strokeWidth")]
    public double StrokeWidth { get; set; } = 2.5;

    [JsonPropertyName("points")]
    public List<double[]>? Points { get; set; }

    [JsonPropertyName("imagePath")]
    public string? ImagePath { get; set; }

    public PdfEditItem Clone() => new()
    {
        Id = Id,
        Type = Type,
        Nx = Nx,
        Ny = Ny,
        Nw = Nw,
        Nh = Nh,
        Text = Text,
        FontSize = FontSize,
        FontFamily = FontFamily,
        Bold = Bold,
        Italic = Italic,
        Color = Color,
        Fill = Fill,
        Opacity = Opacity,
        StrokeWidth = StrokeWidth,
        Points = Points?.Select(p => new[] { p[0], p[1] }).ToList(),
        ImagePath = ImagePath
    };
}

public sealed class PdfPageManifest
{
    [JsonPropertyName("sourcePage")]
    public int SourcePage { get; set; }

    [JsonPropertyName("rotateDelta")]
    public int RotateDelta { get; set; }

    [JsonPropertyName("edits")]
    public List<PdfEditItem> Edits { get; set; } = [];
}

public sealed class PdfEditManifest
{
    [JsonPropertyName("pages")]
    public List<PdfPageManifest> Pages { get; set; } = [];
}
