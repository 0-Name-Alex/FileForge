using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using FileForge.Core.Models;
using FileForge.Core.Services;
using FileForge.Platform.Windows.Memory;
using Microsoft.Win32;
using IOPath = System.IO.Path;

namespace FileForge.App;

public partial class PdfEditorWindow : Window
{
    private readonly PdfEditorService _service = new();
    private readonly string _sessionDir;
    private readonly ObservableCollection<EditorPageState> _pages = [];
    private readonly Stack<List<EditorPageSnapshot>> _undoStack = new();
    private readonly Stack<List<EditorPageSnapshot>> _redoStack = new();

    private string _sourcePdfPath = string.Empty;
    private string _activeTool = "select";
    private string _activeColor = "#111827";
    private double _activeFontSize = 12.0;
    private double _zoom = 1.0;

    private List<PdfTextHit> _currentTextHits = [];
    private PdfEditItem? _selectedEdit;
    private PdfEditItem? _inlineEditingItem;
    private PdfEditItem? _inlinePairedWhiteout;
    private bool _inlineEditingIsNew;

    private DragMode _dragMode = DragMode.None;
    private Point _dragStartPx;
    private PdfEditItem? _dragPreviewItem;
    private List<double[]>? _inkPoints;
    private double _origNx, _origNy, _origNw, _origNh;
    private bool _renderPending;
    private bool _isDirty;
    private bool _openingInlineEdit;

    public string? SavedOutputPath { get; private set; }

    public PdfEditorWindow(string? initialPdfPath = null)
    {
        _sessionDir = IOPath.Combine(IOPath.GetTempPath(), "FileForge_PdfEditor_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_sessionDir);

        InitializeComponent();
        PagesList.ItemsSource = _pages;

        if (!string.IsNullOrWhiteSpace(initialPdfPath) && File.Exists(initialPdfPath))
        {
            Loaded += async (_, _) => await LoadPdfAsync(initialPdfPath);
        }
        else
        {
            Loaded += (_, _) => OnOpenPdfClick(this, new RoutedEventArgs());
        }
    }

    // ── Document Loading ──

    private async void OnOpenPdfClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open PDF to Edit",
            Filter = "PDF Files (*.pdf)|*.pdf|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true)
        {
            await LoadPdfAsync(dlg.FileName);
        }
        else if (string.IsNullOrEmpty(_sourcePdfPath))
        {
            Close();
        }
    }

    private async Task LoadPdfAsync(string pdfPath)
    {
        SetBusy(true, $"Opening {IOPath.GetFileName(pdfPath)}...");
        try
        {
            _sourcePdfPath = pdfPath;
            DocTitleText.Text = IOPath.GetFileName(pdfPath);
            _pages.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            _selectedEdit = null;
            _isDirty = false;

            var thumbDir = IOPath.Combine(_sessionDir, "thumbs_" + Guid.NewGuid().ToString("N"));
            var info = await _service.LoadDocumentAsync(pdfPath, thumbDir);

            for (int i = 0; i < info.Pages.Count; i++)
            {
                var p = info.Pages[i];
                var state = new EditorPageState
                {
                    SourcePage = p.Index,
                    DisplayIndex = i + 1,
                    WidthPt = p.WidthPt,
                    HeightPt = p.HeightPt,
                    RotateDelta = 0,
                    ThumbPath = p.ThumbPath,
                    Thumbnail = LoadFrozenBitmap(p.ThumbPath)
                };
                _pages.Add(state);
            }

            UpdatePageLabels();
            if (_pages.Count > 0)
            {
                PagesList.SelectedIndex = 0;
                await RenderActivePageAsync();
            }
            StatusText.Text = $"Loaded {info.PageCount} page(s) from {IOPath.GetFileName(pdfPath)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not load PDF:\n{ex.Message}", "Open PDF Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private EditorPageState? ActivePage => PagesList.SelectedItem as EditorPageState;

    private async void OnPageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        CommitInlineTextIfOpen();
        _selectedEdit = null;
        if (ActivePage is not null)
        {
            await RenderActivePageAsync();
        }
    }

    private async Task RenderActivePageAsync()
    {
        var page = ActivePage;
        if (page is null || string.IsNullOrEmpty(_sourcePdfPath)) return;

        if (_renderPending) return;
        _renderPending = true;
        try
        {
            var renderDir = IOPath.Combine(_sessionDir, "renders");
            Directory.CreateDirectory(renderDir);
            var tag = Guid.NewGuid().ToString("N")[..8];
            var pngPath = IOPath.Combine(renderDir, $"p{page.SourcePage}_r{page.RotateDelta}_{tag}.png");
            var textPath = IOPath.Combine(renderDir, $"p{page.SourcePage}_r{page.RotateDelta}_{tag}.json");

            var (render, hits) = await _service.RenderPageAsync(
                _sourcePdfPath, page.SourcePage, pngPath, textPath, scale: 2.0, rotateCw: page.RotateDelta);

            page.EffectiveWidthPt = render.WidthPt;
            page.EffectiveHeightPt = render.HeightPt;
            _currentTextHits = hits;

            PageBitmapImage.Source = LoadFrozenBitmap(render.ImagePath);
            ApplyStageDimensions();
            RedrawTextHitOverlay();
            RedrawAnnotations();
            DocSubtitleText.Text = $"Page {page.DisplayIndex} of {_pages.Count}  •  {render.WidthPt:0}×{render.HeightPt:0} pt  •  {hits.Count} editable text blocks";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Render warning: {ex.Message}";
        }
        finally
        {
            _renderPending = false;
        }
    }

    private void ApplyStageDimensions()
    {
        var page = ActivePage;
        if (page is null) return;
        double w = Math.Max(120, page.EffectiveWidthPt * _zoom);
        double h = Math.Max(120, page.EffectiveHeightPt * _zoom);
        PageStage.Width = w;
        PageStage.Height = h;
        ZoomLabel.Text = $"{Math.Round(_zoom * 100)}%";
    }

    // ── Tool Ribbon & Properties ──

    private void OnToolChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb || rb.Tag is not string tool) return;
        CommitInlineTextIfOpen();
        _activeTool = tool;
        if (AnnotationsCanvas is null) return;

        AnnotationsCanvas.Cursor = tool switch
        {
            "select" => Cursors.Arrow,
            "text" => Cursors.IBeam,
            "ink" => Cursors.Pen,
            _ => Cursors.Cross
        };

        TextHitOverlay.Visibility = tool == "text" ? Visibility.Visible : Visibility.Collapsed;
        RedrawTextHitOverlay();
        UpdateToolHint();
    }

    private void UpdateToolHint()
    {
        if (ToolHintText is null) return;
        ToolHintText.Text = _activeTool switch
        {
            "select" => "Click edit to select/move, drag bottom-right corner to resize, double-click text to modify, Del removes.",
            "text" => "Click any blue dashed PDF text box to edit existing text, or click blank space to add new text.",
            "whiteout" => "Drag a rectangle to whiteout (cover) content on the page.",
            "redact" => "Drag a black box to permanently redact sensitive content.",
            "highlight" => "Drag across text or areas to highlight.",
            "ink" => "Hold left mouse button and draw freehand ink on the page.",
            "rect" => "Drag to draw an outline rectangle.",
            "check" => "Click anywhere to place a crisp vector checkmark ✓.",
            _ => ""
        };
    }

    private void OnFontSizeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FontSizeCombo?.SelectedItem is not ComboBoxItem item) return;
        if (!double.TryParse(item.Content?.ToString(), out var size)) return;
        _activeFontSize = size;

        if (_selectedEdit is not null && _selectedEdit.Type == "text")
        {
            PushUndoSnapshot();
            _selectedEdit.FontSize = size;
            _isDirty = true;
            RedrawAnnotations();
        }
    }

    private void OnColorSwatchChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb || rb.Tag is not string hex) return;
        _activeColor = hex;

        if (_selectedEdit is not null && _selectedEdit.Type is "text" or "ink" or "rect" or "check" or "highlight")
        {
            PushUndoSnapshot();
            if (_selectedEdit.Type == "highlight")
                _selectedEdit.Fill = hex;
            else
                _selectedEdit.Color = hex;
            _isDirty = true;
            RedrawAnnotations();
        }
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e)
    {
        _zoom = Math.Min(3.0, Math.Round(_zoom + 0.15, 2));
        ApplyStageDimensions();
        RedrawTextHitOverlay();
        RedrawAnnotations();
    }

    private void OnZoomOutClick(object sender, RoutedEventArgs e)
    {
        _zoom = Math.Max(0.4, Math.Round(_zoom - 0.15, 2));
        ApplyStageDimensions();
        RedrawTextHitOverlay();
        RedrawAnnotations();
    }

    private void OnZoomResetClick(object sender, RoutedEventArgs e)
    {
        _zoom = 1.0;
        ApplyStageDimensions();
        RedrawTextHitOverlay();
        RedrawAnnotations();
    }

    // ── Signature & Image Insertion ──

    private void OnSignClick(object sender, RoutedEventArgs e)
    {
        var page = ActivePage;
        if (page is null) return;
        CommitInlineTextIfOpen();

        var sigPath = IOPath.Combine(_sessionDir, $"sig_{Guid.NewGuid():N}.png");
        var dlg = new SignaturePadDialog(sigPath) { Owner = this };
        if (dlg.ShowDialog() != true || !File.Exists(sigPath)) return;

        PushUndoSnapshot();
        double nw = 0.24;
        double nh = Math.Clamp((nw * page.EffectiveWidthPt / Math.Max(1, page.EffectiveHeightPt)) / Math.Max(0.4, dlg.AspectRatio), 0.04, 0.22);

        var sigEdit = new PdfEditItem
        {
            Type = "signature",
            Nx = 0.38,
            Ny = 0.72,
            Nw = nw,
            Nh = nh,
            ImagePath = sigPath
        };
        page.Edits.Add(sigEdit);
        _selectedEdit = sigEdit;
        _isDirty = true;
        ToolSelect.IsChecked = true;
        UpdatePageLabels();
        RedrawAnnotations();
        StatusText.Text = "Signature added — drag to position or resize from its corner handle.";
    }

    private void OnInsertImageClick(object sender, RoutedEventArgs e)
    {
        var page = ActivePage;
        if (page is null) return;
        CommitInlineTextIfOpen();

        var dlg = new OpenFileDialog
        {
            Title = "Insert Image into PDF",
            Filter = "Image Files (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;

        var destImg = IOPath.Combine(_sessionDir, $"img_{Guid.NewGuid():N}{IOPath.GetExtension(dlg.FileName)}");
        File.Copy(dlg.FileName, destImg, overwrite: true);

        double ratio = 1.4;
        try
        {
            var bmp = LoadFrozenBitmap(destImg);
            if (bmp is not null && bmp.PixelHeight > 0)
                ratio = (double)bmp.PixelWidth / bmp.PixelHeight;
        }
        catch { /* fallback 1.4 */ }

        PushUndoSnapshot();
        double nw = 0.28;
        double nh = Math.Clamp((nw * page.EffectiveWidthPt / Math.Max(1, page.EffectiveHeightPt)) / Math.Max(0.2, ratio), 0.06, 0.45);

        var imgEdit = new PdfEditItem
        {
            Type = "image",
            Nx = 0.36,
            Ny = 0.36,
            Nw = nw,
            Nh = nh,
            ImagePath = destImg
        };
        page.Edits.Add(imgEdit);
        _selectedEdit = imgEdit;
        _isDirty = true;
        ToolSelect.IsChecked = true;
        UpdatePageLabels();
        RedrawAnnotations();
        StatusText.Text = $"Inserted {IOPath.GetFileName(dlg.FileName)} — drag to position or resize.";
    }

    // ── Page Organizer Actions ──

    private void OnRotateLeftClick(object sender, RoutedEventArgs e) => RotateSelectedPage(-90);
    private void OnRotateRightClick(object sender, RoutedEventArgs e) => RotateSelectedPage(90);

    private async void RotateSelectedPage(int deltaDeg)
    {
        var page = ActivePage;
        if (page is null) return;
        CommitInlineTextIfOpen();
        PushUndoSnapshot();

        page.RotateDelta = ((page.RotateDelta + deltaDeg) % 360 + 360) % 360;
        RotatePageEdits(page.Edits, deltaDeg);
        _isDirty = true;
        await RenderActivePageAsync();
        StatusText.Text = $"Rotated page {page.DisplayIndex} ({deltaDeg:+#;-#;0}°).";
    }

    private void OnMovePageUpClick(object sender, RoutedEventArgs e)
    {
        int idx = PagesList.SelectedIndex;
        if (idx <= 0) return;
        CommitInlineTextIfOpen();
        PushUndoSnapshot();

        (_pages[idx], _pages[idx - 1]) = (_pages[idx - 1], _pages[idx]);
        UpdatePageLabels();
        PagesList.SelectedIndex = idx - 1;
        _isDirty = true;
    }

    private void OnMovePageDownClick(object sender, RoutedEventArgs e)
    {
        int idx = PagesList.SelectedIndex;
        if (idx < 0 || idx >= _pages.Count - 1) return;
        CommitInlineTextIfOpen();
        PushUndoSnapshot();

        (_pages[idx], _pages[idx + 1]) = (_pages[idx + 1], _pages[idx]);
        UpdatePageLabels();
        PagesList.SelectedIndex = idx + 1;
        _isDirty = true;
    }

    private void OnDuplicatePageClick(object sender, RoutedEventArgs e)
    {
        var page = ActivePage;
        int idx = PagesList.SelectedIndex;
        if (page is null || idx < 0) return;
        CommitInlineTextIfOpen();
        PushUndoSnapshot();

        var copy = page.Clone();
        _pages.Insert(idx + 1, copy);
        UpdatePageLabels();
        PagesList.SelectedIndex = idx + 1;
        _isDirty = true;
        StatusText.Text = $"Duplicated page {idx + 1}.";
    }

    private void OnDeletePageClick(object sender, RoutedEventArgs e)
    {
        int idx = PagesList.SelectedIndex;
        if (idx < 0) return;
        if (_pages.Count <= 1)
        {
            MessageBox.Show(this, "A PDF must keep at least 1 page.", "Cannot Delete Last Page",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        CommitInlineTextIfOpen();
        PushUndoSnapshot();

        _pages.RemoveAt(idx);
        UpdatePageLabels();
        PagesList.SelectedIndex = Math.Min(idx, _pages.Count - 1);
        _isDirty = true;
        StatusText.Text = "Removed page.";
    }

    private void UpdatePageLabels()
    {
        for (int i = 0; i < _pages.Count; i++)
        {
            _pages[i].DisplayIndex = i + 1;
            _pages[i].RefreshDisplay();
        }
        PageCountBadge.Text = _pages.Count.ToString();
    }

    // ── Canvas Interaction (Select / Move / Resize / Draw / Inline Text) ──

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        var page = ActivePage;
        if (page is null || PageStage.ActualWidth <= 1 || PageStage.ActualHeight <= 1) return;

        CommitInlineTextIfOpen();
        var pos = e.GetPosition(AnnotationsCanvas);
        double w = PageStage.Width;
        double h = PageStage.Height;

        if (_activeTool == "select")
        {
            // Check corner resize handle of currently selected item first
            if (_selectedEdit is not null && IsInResizeHandle(pos, _selectedEdit, w, h))
            {
                PushUndoSnapshot();
                _dragMode = DragMode.Resize;
                _dragStartPx = pos;
                _origNx = _selectedEdit.Nx;
                _origNy = _selectedEdit.Ny;
                _origNw = _selectedEdit.Nw;
                _origNh = _selectedEdit.Nh;
                AnnotationsCanvas.CaptureMouse();
                return;
            }

            var hit = HitTestAnnotation(pos, page, w, h);
            _selectedEdit = hit;
            RedrawAnnotations();

            if (hit is not null)
            {
                if (e.ClickCount == 2 && hit.Type == "text")
                {
                    _dragMode = DragMode.None;
                    AnnotationsCanvas.ReleaseMouseCapture();
                    BeginInlineTextEdit(hit, pairedWhiteout: null, isNew: false);
                    e.Handled = true;
                    return;
                }
                PushUndoSnapshot();
                _dragMode = DragMode.Move;
                _dragStartPx = pos;
                _origNx = hit.Nx;
                _origNy = hit.Ny;
                _origNw = hit.Nw;
                _origNh = hit.Nh;
                AnnotationsCanvas.CaptureMouse();
            }
            return;
        }

        if (_activeTool == "text")
        {
            double nx = pos.X / w;
            double ny = pos.Y / h;

            // Check if clicking an existing editable annotation first
            var existing = HitTestAnnotation(pos, page, w, h);
            if (existing is { Type: "text" })
            {
                _selectedEdit = existing;
                BeginInlineTextEdit(existing, pairedWhiteout: null, isNew: false);
                e.Handled = true;
                return;
            }

            // Check if user clicked on an extracted PDF text line (Sejda inline edit!)
            var pdfHit = _currentTextHits.FirstOrDefault(t =>
                nx >= t.Nx - 0.005 && nx <= t.Nx + t.Nw + 0.005 &&
                ny >= t.Ny - 0.005 && ny <= t.Ny + t.Nh + 0.005);

            PushUndoSnapshot();
            if (pdfHit is not null)
            {
                double padX = 0.004;
                double padY = 0.003;
                var whiteout = new PdfEditItem
                {
                    Type = "whiteout",
                    Nx = Math.Max(0, pdfHit.Nx - padX),
                    Ny = Math.Max(0, pdfHit.Ny - padY),
                    Nw = Math.Min(1.0, pdfHit.Nw + padX * 2),
                    Nh = Math.Min(1.0, pdfHit.Nh + padY * 2)
                };
                var textEdit = new PdfEditItem
                {
                    Type = "text",
                    Nx = pdfHit.Nx,
                    Ny = pdfHit.Ny,
                    Nw = Math.Max(pdfHit.Nw + 0.08, 0.16),
                    Nh = Math.Max(pdfHit.Nh + 0.008, 0.025),
                    Text = pdfHit.Text,
                    FontSize = pdfHit.FontSize > 4 ? Math.Round(pdfHit.FontSize, 1) : _activeFontSize,
                    Color = _activeColor
                };
                page.Edits.Add(whiteout);
                page.Edits.Add(textEdit);
                _selectedEdit = textEdit;
                _isDirty = true;
                UpdatePageLabels();
                BeginInlineTextEdit(textEdit, whiteout, isNew: false);
                RedrawAnnotations();
                StatusText.Text = "Editing text — type your changes and press Enter (or click outside) to commit.";
                e.Handled = true;
                return;
            }

            // Blank space -> create brand new text edit
            var newText = new PdfEditItem
            {
                Type = "text",
                Nx = Math.Clamp(nx, 0.02, 0.85),
                Ny = Math.Clamp(ny, 0.02, 0.92),
                Nw = 0.25,
                Nh = 0.032,
                Text = "Text",
                FontSize = _activeFontSize,
                Color = _activeColor
            };
            page.Edits.Add(newText);
            _selectedEdit = newText;
            _isDirty = true;
            UpdatePageLabels();
            BeginInlineTextEdit(newText, pairedWhiteout: null, isNew: true);
            RedrawAnnotations();
            e.Handled = true;
            return;
        }

        if (_activeTool == "check")
        {
            PushUndoSnapshot();
            double sizeW = 0.035;
            double sizeH = sizeW * (page.EffectiveWidthPt / Math.Max(1, page.EffectiveHeightPt));
            var chk = new PdfEditItem
            {
                Type = "check",
                Nx = Math.Clamp(pos.X / w - sizeW / 2, 0, 1 - sizeW),
                Ny = Math.Clamp(pos.Y / h - sizeH / 2, 0, 1 - sizeH),
                Nw = sizeW,
                Nh = sizeH,
                Color = _activeColor == "#FACC15" ? "#15803D" : _activeColor,
                StrokeWidth = 2.5
            };
            page.Edits.Add(chk);
            _selectedEdit = chk;
            _isDirty = true;
            UpdatePageLabels();
            RedrawAnnotations();
            return;
        }

        if (_activeTool == "ink")
        {
            PushUndoSnapshot();
            _dragMode = DragMode.DrawInk;
            _inkPoints = [[pos.X / w, pos.Y / h]];
            _dragPreviewItem = new PdfEditItem
            {
                Type = "ink",
                Color = _activeColor,
                StrokeWidth = 2.5,
                Points = _inkPoints
            };
            page.Edits.Add(_dragPreviewItem);
            AnnotationsCanvas.CaptureMouse();
            RedrawAnnotations();
            return;
        }

        if (_activeTool is "whiteout" or "redact" or "highlight" or "rect")
        {
            PushUndoSnapshot();
            _dragMode = DragMode.DrawBox;
            _dragStartPx = pos;
            _dragPreviewItem = new PdfEditItem
            {
                Type = _activeTool,
                Nx = pos.X / w,
                Ny = pos.Y / h,
                Nw = 0.005,
                Nh = 0.005,
                Color = _activeTool == "rect" ? _activeColor : "#000000",
                Fill = _activeTool == "highlight" ? (_activeColor == "#111827" ? "#FACC15" : _activeColor) : "#FACC15",
                Opacity = _activeTool == "highlight" ? 0.36 : 1.0,
                StrokeWidth = 2.0
            };
            page.Edits.Add(_dragPreviewItem);
            AnnotationsCanvas.CaptureMouse();
            RedrawAnnotations();
        }
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragMode == DragMode.None || ActivePage is null) return;
        var pos = e.GetPosition(AnnotationsCanvas);
        double w = Math.Max(1, PageStage.Width);
        double h = Math.Max(1, PageStage.Height);

        if (_dragMode == DragMode.Move && _selectedEdit is not null)
        {
            double dx = (pos.X - _dragStartPx.X) / w;
            double dy = (pos.Y - _dragStartPx.Y) / h;
            _selectedEdit.Nx = Math.Clamp(_origNx + dx, 0, Math.Max(0, 1.0 - _selectedEdit.Nw));
            _selectedEdit.Ny = Math.Clamp(_origNy + dy, 0, Math.Max(0, 1.0 - _selectedEdit.Nh));
            _isDirty = true;
            RedrawAnnotations();
        }
        else if (_dragMode == DragMode.Resize && _selectedEdit is not null)
        {
            double dx = (pos.X - _dragStartPx.X) / w;
            double dy = (pos.Y - _dragStartPx.Y) / h;
            _selectedEdit.Nw = Math.Clamp(_origNw + dx, 0.02, 1.0 - _origNx);
            _selectedEdit.Nh = Math.Clamp(_origNh + dy, 0.015, 1.0 - _origNy);
            _isDirty = true;
            RedrawAnnotations();
        }
        else if (_dragMode == DragMode.DrawBox && _dragPreviewItem is not null)
        {
            double x0 = Math.Clamp(Math.Min(_dragStartPx.X, pos.X) / w, 0, 1);
            double y0 = Math.Clamp(Math.Min(_dragStartPx.Y, pos.Y) / h, 0, 1);
            double x1 = Math.Clamp(Math.Max(_dragStartPx.X, pos.X) / w, 0, 1);
            double y1 = Math.Clamp(Math.Max(_dragStartPx.Y, pos.Y) / h, 0, 1);
            _dragPreviewItem.Nx = x0;
            _dragPreviewItem.Ny = y0;
            _dragPreviewItem.Nw = Math.Max(0.008, x1 - x0);
            _dragPreviewItem.Nh = Math.Max(0.006, y1 - y0);
            _isDirty = true;
            RedrawAnnotations();
        }
        else if (_dragMode == DragMode.DrawInk && _inkPoints is not null)
        {
            double nx = Math.Clamp(pos.X / w, 0, 1);
            double ny = Math.Clamp(pos.Y / h, 0, 1);
            var last = _inkPoints[^1];
            if (Math.Abs(nx - last[0]) + Math.Abs(ny - last[1]) > 0.003)
            {
                _inkPoints.Add([nx, ny]);
                _isDirty = true;
                RedrawAnnotations();
            }
        }
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode == DragMode.None) return;

        if ((_dragMode == DragMode.DrawBox || _dragMode == DragMode.DrawInk) && _dragPreviewItem is not null && ActivePage is not null)
        {
            if (_dragMode == DragMode.DrawBox && (_dragPreviewItem.Nw < 0.015 && _dragPreviewItem.Nh < 0.015))
            {
                // Accidental tiny click — remove and revert undo snapshot
                ActivePage.Edits.Remove(_dragPreviewItem);
                if (_undoStack.Count > 0) _undoStack.Pop();
            }
            else if (_dragMode == DragMode.DrawInk && (_dragPreviewItem.Points?.Count ?? 0) < 2)
            {
                ActivePage.Edits.Remove(_dragPreviewItem);
                if (_undoStack.Count > 0) _undoStack.Pop();
            }
            else
            {
                _selectedEdit = _dragPreviewItem;
                UpdatePageLabels();
            }
        }

        _dragMode = DragMode.None;
        _dragPreviewItem = null;
        _inkPoints = null;
        AnnotationsCanvas.ReleaseMouseCapture();
        RedrawAnnotations();
    }

    private void BeginInlineTextEdit(PdfEditItem item, PdfEditItem? pairedWhiteout, bool isNew)
    {
        _openingInlineEdit = true;
        _inlineEditingItem = item;
        _inlinePairedWhiteout = pairedWhiteout;
        _inlineEditingIsNew = isNew;

        double w = PageStage.Width;
        double h = PageStage.Height;
        double left = Math.Max(0, item.Nx * w - 4);
        double top = Math.Max(0, item.Ny * h - 3);
        double minW = Math.Max(160, item.Nw * w);

        Canvas.SetLeft(InlineTextBox, left);
        Canvas.SetTop(InlineTextBox, top);
        InlineTextBox.MinWidth = minW;
        InlineTextBox.MaxWidth = Math.Max(minW, w - left - 8);
        InlineTextBox.FontSize = Math.Max(9, item.FontSize * _zoom);
        InlineTextBox.Foreground = ParseBrush(item.Color, "#111827");
        InlineTextBox.Text = item.Text ?? string.Empty;
        InlineTextBox.Visibility = Visibility.Visible;

        RedrawAnnotations();

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (InlineTextBox.Visibility == Visibility.Visible)
            {
                InlineTextBox.Focus();
                Keyboard.Focus(InlineTextBox);
                InlineTextBox.SelectAll();
            }
            _openingInlineEdit = false;
        });
    }

    private void OnInlineTextKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            CommitInlineTextIfOpen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CancelInlineTextIfOpen();
            e.Handled = true;
        }
    }

    private void OnInlineTextLostFocus(object sender, RoutedEventArgs e)
    {
        if (_openingInlineEdit) return;
        CommitInlineTextIfOpen();
    }

    private void CommitInlineTextIfOpen()
    {
        if (_inlineEditingItem is null || InlineTextBox.Visibility != Visibility.Visible) return;

        var item = _inlineEditingItem;
        var whiteout = _inlinePairedWhiteout;
        string entered = InlineTextBox.Text;

        _inlineEditingItem = null;
        _inlinePairedWhiteout = null;
        InlineTextBox.Visibility = Visibility.Collapsed;

        if (string.IsNullOrWhiteSpace(entered))
        {
            ActivePage?.Edits.Remove(item);
            if (whiteout is not null) ActivePage?.Edits.Remove(whiteout);
            _selectedEdit = null;
        }
        else
        {
            item.Text = entered.Trim();
            _isDirty = true;
        }

        UpdatePageLabels();
        RedrawAnnotations();
    }

    private void CancelInlineTextIfOpen()
    {
        if (_inlineEditingItem is null) return;
        if (_inlineEditingIsNew)
        {
            ActivePage?.Edits.Remove(_inlineEditingItem);
            if (_inlinePairedWhiteout is not null) ActivePage?.Edits.Remove(_inlinePairedWhiteout);
            _selectedEdit = null;
        }
        _inlineEditingItem = null;
        _inlinePairedWhiteout = null;
        InlineTextBox.Visibility = Visibility.Collapsed;
        UpdatePageLabels();
        RedrawAnnotations();
    }

    // ── Canvas Visual Rendering ──

    private void RedrawTextHitOverlay()
    {
        TextHitOverlay.Children.Clear();
        if (_activeTool != "text" || _currentTextHits.Count == 0) return;

        double w = PageStage.Width;
        double h = PageStage.Height;
        var stroke = new SolidColorBrush(Color.FromArgb(140, 37, 99, 235));
        var fill = new SolidColorBrush(Color.FromArgb(20, 59, 130, 246));

        foreach (var hit in _currentTextHits)
        {
            var rect = new Rectangle
            {
                Width = Math.Max(4, hit.Nw * w),
                Height = Math.Max(4, hit.Nh * h),
                Stroke = stroke,
                StrokeThickness = 1,
                StrokeDashArray = [3, 2],
                Fill = fill,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(rect, hit.Nx * w);
            Canvas.SetTop(rect, hit.Ny * h);
            TextHitOverlay.Children.Add(rect);
        }
    }

    private void RedrawAnnotations()
    {
        AnnotationsCanvas.Children.Clear();
        var page = ActivePage;
        if (page is null) return;

        double w = PageStage.Width;
        double h = PageStage.Height;

        foreach (var item in page.Edits)
        {
            if (ReferenceEquals(item, _inlineEditingItem)) continue;

            UIElement? visual = item.Type switch
            {
                "whiteout" => new Rectangle
                {
                    Width = Math.Max(4, item.Nw * w),
                    Height = Math.Max(4, item.Nh * h),
                    Fill = Brushes.White,
                    Stroke = ReferenceEquals(item, _selectedEdit) ? Brushes.DodgerBlue : new SolidColorBrush(Color.FromArgb(60, 148, 163, 184)),
                    StrokeThickness = 1
                },
                "redact" => new Rectangle
                {
                    Width = Math.Max(4, item.Nw * w),
                    Height = Math.Max(4, item.Nh * h),
                    Fill = Brushes.Black
                },
                "highlight" => new Rectangle
                {
                    Width = Math.Max(4, item.Nw * w),
                    Height = Math.Max(4, item.Nh * h),
                    Fill = ParseBrush(item.Fill, "#FACC15"),
                    Opacity = Math.Clamp(item.Opacity, 0.15, 0.75)
                },
                "rect" => new Rectangle
                {
                    Width = Math.Max(4, item.Nw * w),
                    Height = Math.Max(4, item.Nh * h),
                    Fill = Brushes.Transparent,
                    Stroke = ParseBrush(item.Color, "#DC2626"),
                    StrokeThickness = Math.Max(1, item.StrokeWidth * _zoom)
                },
                "text" => new TextBlock
                {
                    Text = item.Text,
                    FontSize = Math.Max(6, item.FontSize * _zoom),
                    Foreground = ParseBrush(item.Color, "#111827"),
                    FontFamily = new FontFamily("Segoe UI")
                },
                "check" => CreateCheckmarkVisual(item, w, h),
                "ink" => CreateInkVisual(item, w, h),
                "image" or "signature" => CreateImageVisual(item, w, h),
                _ => null
            };

            if (visual is null) continue;

            if (item.Type != "ink")
            {
                Canvas.SetLeft(visual, item.Nx * w);
                Canvas.SetTop(visual, item.Ny * h);
            }
            AnnotationsCanvas.Children.Add(visual);

            if (ReferenceEquals(item, _selectedEdit) && item.Type != "ink")
            {
                DrawSelectionChrome(item, w, h);
            }
        }
    }

    private FrameworkElement CreateCheckmarkVisual(PdfEditItem item, double w, double h)
    {
        double cw = Math.Max(12, item.Nw * w);
        double ch = Math.Max(12, item.Nh * h);
        var path = new System.Windows.Shapes.Path
        {
            Stroke = ParseBrush(item.Color, "#15803D"),
            StrokeThickness = Math.Max(2, 2.6 * _zoom),
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Data = Geometry.Parse($"M {cw * 0.12:0.##},{ch * 0.52:0.##} L {cw * 0.42:0.##},{ch * 0.84:0.##} L {cw * 0.90:0.##},{ch * 0.18:0.##}")
        };
        return path;
    }

    private Polyline? CreateInkVisual(PdfEditItem item, double w, double h)
    {
        if (item.Points is null || item.Points.Count < 2) return null;
        var poly = new Polyline
        {
            Stroke = ParseBrush(item.Color, "#1D4ED8"),
            StrokeThickness = Math.Max(1.5, item.StrokeWidth * _zoom),
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        foreach (var pt in item.Points)
        {
            if (pt.Length >= 2)
                poly.Points.Add(new Point(pt[0] * w, pt[1] * h));
        }
        return poly;
    }

    private FrameworkElement CreateImageVisual(PdfEditItem item, double w, double h)
    {
        var bmp = LoadFrozenBitmap(item.ImagePath);
        if (bmp is null)
        {
            return new Border
            {
                Width = Math.Max(16, item.Nw * w),
                Height = Math.Max(16, item.Nh * h),
                BorderBrush = Brushes.Gray,
                BorderThickness = new Thickness(1)
            };
        }
        var img = new Image
        {
            Source = bmp,
            Width = Math.Max(12, item.Nw * w),
            Height = Math.Max(12, item.Nh * h),
            Stretch = Stretch.Fill
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        return img;
    }

    private void DrawSelectionChrome(PdfEditItem item, double w, double h)
    {
        double left = item.Nx * w;
        double top = item.Ny * h;
        double boxW = Math.Max(18, item.Nw * w);
        double boxH = Math.Max(14, item.Nh * h);

        var outline = new Rectangle
        {
            Width = boxW + 4,
            Height = boxH + 4,
            Stroke = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)),
            StrokeThickness = 1.5,
            StrokeDashArray = [4, 2],
            IsHitTestVisible = false
        };
        Canvas.SetLeft(outline, left - 2);
        Canvas.SetTop(outline, top - 2);
        AnnotationsCanvas.Children.Add(outline);

        var handle = new Rectangle
        {
            Width = 9,
            Height = 9,
            Fill = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)),
            Stroke = Brushes.White,
            StrokeThickness = 1.5,
            Cursor = Cursors.SizeNWSE,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(handle, left + boxW - 3);
        Canvas.SetTop(handle, top + boxH - 3);
        AnnotationsCanvas.Children.Add(handle);
    }

    private static bool IsInResizeHandle(Point pos, PdfEditItem item, double w, double h)
    {
        if (item.Type == "ink") return false;
        double hx = item.Nx * w + Math.Max(18, item.Nw * w);
        double hy = item.Ny * h + Math.Max(14, item.Nh * h);
        return Math.Abs(pos.X - hx) <= 10 && Math.Abs(pos.Y - hy) <= 10;
    }

    private static PdfEditItem? HitTestAnnotation(Point pos, EditorPageState page, double w, double h)
    {
        double nx = pos.X / w;
        double ny = pos.Y / h;
        for (int i = page.Edits.Count - 1; i >= 0; i--)
        {
            var item = page.Edits[i];
            if (item.Type == "ink" && item.Points is not null)
            {
                if (item.Points.Any(pt => pt.Length >= 2 && Math.Abs(pt[0] - nx) < 0.02 && Math.Abs(pt[1] - ny) < 0.02))
                    return item;
                continue;
            }

            double hitW = Math.Max(item.Nw, 0.04);
            double hitH = Math.Max(item.Nh, 0.025);
            if (nx >= item.Nx - 0.005 && nx <= item.Nx + hitW + 0.005 &&
                ny >= item.Ny - 0.005 && ny <= item.Ny + hitH + 0.005)
            {
                return item;
            }
        }
        return null;
    }

    // ── Undo / Redo / Delete ──

    private void PushUndoSnapshot()
    {
        _undoStack.Push(CaptureSnapshot());
        _redoStack.Clear();
    }

    private List<EditorPageSnapshot> CaptureSnapshot()
    {
        return _pages.Select(p => new EditorPageSnapshot(
            p.SourcePage, p.RotateDelta, p.WidthPt, p.HeightPt, p.ThumbPath,
            p.Edits.Select(e => e.Clone()).ToList())).ToList();
    }

    private async Task RestoreSnapshotAsync(List<EditorPageSnapshot> snap)
    {
        int prevIndex = PagesList.SelectedIndex;
        _pages.Clear();
        foreach (var s in snap)
        {
            var state = new EditorPageState
            {
                SourcePage = s.SourcePage,
                RotateDelta = s.RotateDelta,
                WidthPt = s.WidthPt,
                HeightPt = s.HeightPt,
                ThumbPath = s.ThumbPath,
                Thumbnail = LoadFrozenBitmap(s.ThumbPath)
            };
            foreach (var ed in s.Edits) state.Edits.Add(ed.Clone());
            _pages.Add(state);
        }
        UpdatePageLabels();
        if (_pages.Count > 0)
        {
            PagesList.SelectedIndex = Math.Clamp(prevIndex, 0, _pages.Count - 1);
            await RenderActivePageAsync();
        }
    }

    private async void OnUndoClick(object sender, RoutedEventArgs e)
    {
        if (_undoStack.Count == 0) return;
        CommitInlineTextIfOpen();
        _redoStack.Push(CaptureSnapshot());
        await RestoreSnapshotAsync(_undoStack.Pop());
        _selectedEdit = null;
        StatusText.Text = "Undid last change.";
    }

    private async void OnRedoClick(object sender, RoutedEventArgs e)
    {
        if (_redoStack.Count == 0) return;
        CommitInlineTextIfOpen();
        _undoStack.Push(CaptureSnapshot());
        await RestoreSnapshotAsync(_redoStack.Pop());
        _selectedEdit = null;
        StatusText.Text = "Redid change.";
    }

    private void OnDeleteSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_selectedEdit is null || ActivePage is null) return;
        PushUndoSnapshot();
        ActivePage.Edits.Remove(_selectedEdit);
        _selectedEdit = null;
        _isDirty = true;
        UpdatePageLabels();
        RedrawAnnotations();
        StatusText.Text = "Deleted selected annotation.";
    }

    // ── Keyboard Shortcuts ──

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (InlineTextBox.Visibility == Visibility.Visible) return;

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.Z) { OnUndoClick(sender, e); e.Handled = true; }
            else if (e.Key == Key.Y) { OnRedoClick(sender, e); e.Handled = true; }
            else if (e.Key == Key.S) { OnSavePdfClick(sender, e); e.Handled = true; }
            else if (e.Key == Key.OemPlus || e.Key == Key.Add) { OnZoomInClick(sender, e); e.Handled = true; }
            else if (e.Key == Key.OemMinus || e.Key == Key.Subtract) { OnZoomOutClick(sender, e); e.Handled = true; }
            return;
        }

        if ((e.Key == Key.Enter || e.Key == Key.F2) && _selectedEdit is { Type: "text" })
        {
            BeginInlineTextEdit(_selectedEdit, pairedWhiteout: null, isNew: false);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Delete && _selectedEdit is not null)
        {
            OnDeleteSelectedClick(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.V) ToolSelect.IsChecked = true;
        else if (e.Key == Key.T) ToolText.IsChecked = true;
        else if (e.Key == Key.W) ToolWhiteout.IsChecked = true;
        else if (e.Key == Key.X) ToolRedact.IsChecked = true;
        else if (e.Key == Key.H) ToolHighlight.IsChecked = true;
        else if (e.Key == Key.D) ToolInk.IsChecked = true;
        else if (e.Key == Key.R) ToolRect.IsChecked = true;
        else if (e.Key == Key.C) ToolCheck.IsChecked = true;
        else if (e.Key == Key.S) OnSignClick(sender, e);
        else if (e.Key == Key.I) OnInsertImageClick(sender, e);
    }

    // ── Apply & Save Edited PDF ──

    private async void OnSavePdfClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_sourcePdfPath) || _pages.Count == 0) return;
        CommitInlineTextIfOpen();

        var dir = IOPath.GetDirectoryName(_sourcePdfPath) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var baseName = IOPath.GetFileNameWithoutExtension(_sourcePdfPath);
        var dlg = new SaveFileDialog
        {
            Title = "Save Edited PDF",
            InitialDirectory = dir,
            FileName = $"{baseName}_edited.pdf",
            Filter = "PDF Files (*.pdf)|*.pdf",
            DefaultExt = ".pdf"
        };
        if (dlg.ShowDialog(this) != true) return;

        SetBusy(true, $"Saving {IOPath.GetFileName(dlg.FileName)}...");
        try
        {
            var manifest = new PdfEditManifest
            {
                Pages = _pages.Select(p => new PdfPageManifest
                {
                    SourcePage = p.SourcePage,
                    RotateDelta = p.RotateDelta,
                    Edits = p.Edits.Select(ed => ed.Clone()).ToList()
                }).ToList()
            };
            var manifestPath = IOPath.Combine(_sessionDir, $"manifest_{Guid.NewGuid():N}.json");
            await _service.ApplyEditsAndSaveAsync(_sourcePdfPath, dlg.FileName, manifest, manifestPath);

            SavedOutputPath = dlg.FileName;
            _isDirty = false;
            StatusText.Text = $"Saved edited PDF → {dlg.FileName}";

            var res = MessageBox.Show(this,
                $"Edited PDF saved successfully:\n{dlg.FileName}\n\nShow file in Explorer?",
                "PDF Saved", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (res == MessageBoxResult.Yes)
            {
                Process.Start("explorer.exe", $"/select,\"{dlg.FileName}\"");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to save PDF:\n{ex.Message}", "Save PDF Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    // ── Helpers & Cleanup ──

    private void SetBusy(bool busy, string message = "")
    {
        BusyOverlay.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BusyMessageText.Text = message;
    }

    private static BitmapImage? LoadFrozenBitmap(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static SolidColorBrush ParseBrush(string? hex, string fallback)
    {
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(string.IsNullOrWhiteSpace(hex) ? fallback : hex);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
        catch
        {
            return Brushes.Black;
        }
    }

    private static void RotatePageEdits(List<PdfEditItem> edits, int deltaDeg)
    {
        int steps = ((deltaDeg / 90) % 4 + 4) % 4;
        for (int s = 0; s < steps; s++)
        {
            foreach (var ed in edits)
            {
                if (ed.Type == "ink" && ed.Points is not null)
                {
                    foreach (var pt in ed.Points)
                    {
                        if (pt.Length < 2) continue;
                        double x = pt[0], y = pt[1];
                        pt[0] = 1.0 - y;
                        pt[1] = x;
                    }
                    continue;
                }
                double nx = ed.Nx, ny = ed.Ny, nw = ed.Nw, nh = ed.Nh;
                ed.Nx = 1.0 - (ny + nh);
                ed.Ny = nx;
                ed.Nw = nh;
                ed.Nh = nw;
            }
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_isDirty)
        {
            var res = MessageBox.Show(this,
                "You have unsaved PDF edits. Discard changes and close?",
                "Unsaved PDF Changes",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (res != MessageBoxResult.Yes)
                e.Cancel = true;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        PageBitmapImage.Source = null;
        _pages.Clear();
        try
        {
            if (Directory.Exists(_sessionDir))
                Directory.Delete(_sessionDir, recursive: true);
        }
        catch { /* best-effort cleanup */ }
        MemoryOptimizer.TrimWorkingSet();
    }

    private enum DragMode { None, Move, Resize, DrawBox, DrawInk }

    private sealed record EditorPageSnapshot(
        int SourcePage,
        int RotateDelta,
        double WidthPt,
        double HeightPt,
        string ThumbPath,
        List<PdfEditItem> Edits);

    private sealed class EditorPageState : INotifyPropertyChanged
    {
        public int SourcePage { get; init; }
        public int DisplayIndex { get; set; }
        public double WidthPt { get; init; }
        public double HeightPt { get; init; }
        public double EffectiveWidthPt { get; set; }
        public double EffectiveHeightPt { get; set; }
        public string ThumbPath { get; init; } = string.Empty;
        public BitmapImage? Thumbnail { get; init; }
        public List<PdfEditItem> Edits { get; } = [];

        private int _rotateDelta;
        public int RotateDelta
        {
            get => _rotateDelta;
            set
            {
                if (_rotateDelta != value)
                {
                    _rotateDelta = value;
                    OnPropertyChanged();
                }
            }
        }

        public string DisplayLabel => $"Page {DisplayIndex}";
        public string EditSummary => Edits.Count > 0 ? $"{Edits.Count} edit{(Edits.Count == 1 ? "" : "s")}" : "";

        public void RefreshDisplay()
        {
            OnPropertyChanged(nameof(DisplayLabel));
            OnPropertyChanged(nameof(EditSummary));
        }

        public EditorPageState Clone()
        {
            var copy = new EditorPageState
            {
                SourcePage = SourcePage,
                DisplayIndex = DisplayIndex,
                WidthPt = WidthPt,
                HeightPt = HeightPt,
                EffectiveWidthPt = EffectiveWidthPt,
                EffectiveHeightPt = EffectiveHeightPt,
                RotateDelta = RotateDelta,
                ThumbPath = ThumbPath,
                Thumbnail = Thumbnail
            };
            foreach (var ed in Edits) copy.Edits.Add(ed.Clone());
            return copy;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
