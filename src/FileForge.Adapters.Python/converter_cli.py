#!/usr/bin/env python3
"""
FileForge Python Conversion Bridge
Fast, lightweight, lazy-loaded worker for image, office, and document transcoding.
Includes PDF Power Tools: Merge to Single PDF, Split to Pages / Images.
Invoked on-demand and exits immediately to release memory.
"""

import sys
import os
import argparse
import json
import tempfile
from pathlib import Path

def convert_image(source: Path, target: Path, quality: int = 85, width: int = None, height: int = None):
    from PIL import Image

    with Image.open(source) as img:
        target_ext = target.suffix.lower().lstrip('.')
        
        # Format normalization
        if target_ext in ('jpg', 'jpeg'):
            if img.mode in ('RGBA', 'LA', 'P'):
                # White background for transparency
                background = Image.new('RGB', img.size, (255, 255, 255))
                background.paste(img, mask=img.split()[-1] if img.mode in ('RGBA', 'LA') else None)
                img = background
            elif img.mode != 'RGB':
                img = img.convert('RGB')
        elif target_ext == 'png':
            pass
        elif target_ext == 'webp':
            if img.mode not in ('RGB', 'RGBA'):
                img = img.convert('RGBA')

        # Optional resize
        if width or height:
            orig_w, orig_h = img.size
            if width and height:
                new_size = (width, height)
            elif width:
                new_size = (width, int(orig_h * (width / orig_w)))
            else:
                new_size = (int(orig_w * (height / orig_h)), height)
            img = img.resize(new_size, Image.Resampling.LANCZOS)

        target.parent.mkdir(parents=True, exist_ok=True)
        
        save_kwargs = {}
        if target_ext in ('jpg', 'jpeg', 'webp'):
            save_kwargs['quality'] = quality
        elif target_ext == 'ico':
            save_kwargs['sizes'] = [(16, 16), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)]

        img.save(target, **save_kwargs)
        return True

def convert_excel(source: Path, target: Path):
    target_ext = target.suffix.lower().lstrip('.')
    source_ext = source.suffix.lower().lstrip('.')
    
    if source_ext == 'xlsx' and target_ext in ('csv', 'tsv'):
        import openpyxl
        import csv
        
        wb = openpyxl.load_workbook(source, data_only=True, read_only=True)
        sheet = wb.active
        delimiter = '\t' if target_ext == 'tsv' else ','
        
        target.parent.mkdir(parents=True, exist_ok=True)
        with open(target, 'w', newline='', encoding='utf-8') as f:
            writer = csv.writer(f, delimiter=delimiter)
            for row in sheet.iter_rows(values_only=True):
                writer.writerow([cell if cell is not None else '' for cell in row])
        return True

    elif source_ext in ('csv', 'tsv') and target_ext == 'xlsx':
        import openpyxl
        import csv
        
        delimiter = '\t' if source_ext == 'tsv' else ','
        wb = openpyxl.Workbook()
        ws = wb.active
        
        with open(source, 'r', encoding='utf-8', errors='replace') as f:
            reader = csv.reader(f, delimiter=delimiter)
            for row in reader:
                ws.append(row)
                
        target.parent.mkdir(parents=True, exist_ok=True)
        wb.save(target)
        return True

    elif source_ext == 'xlsx' and target_ext == 'json':
        import openpyxl
        
        wb = openpyxl.load_workbook(source, data_only=True, read_only=True)
        sheet = wb.active
        rows = list(sheet.iter_rows(values_only=True))
        if not rows:
            data = []
        else:
            headers = [str(c) if c is not None else f"col_{i}" for i, c in enumerate(rows[0])]
            data = []
            for r in rows[1:]:
                row_dict = {headers[i]: r[i] for i in range(min(len(headers), len(r)))}
                data.append(row_dict)
                
        target.parent.mkdir(parents=True, exist_ok=True)
        with open(target, 'w', encoding='utf-8') as f:
            json.dump(data, f, indent=2, default=str)
        return True

    return False

def convert_presentation(source: Path, target: Path):
    source_ext = source.suffix.lower().lstrip('.')
    target_ext = target.suffix.lower().lstrip('.')
    target.parent.mkdir(parents=True, exist_ok=True)

    # PPT / PPTX -> PDF via PowerPoint COM
    if target_ext == 'pdf':
        import subprocess
        abs_src = str(source.resolve()).replace("'", "''")
        abs_dst = str(target.resolve()).replace("'", "''")
        ps_cmd = (
            f"$src = '{abs_src}'; "
            f"$dst = '{abs_dst}'; "
            f"$ppt = New-Object -ComObject PowerPoint.Application; "
            f"try {{ $p = $ppt.Presentations.Open($src, [Microsoft.Office.Core.MsoTriState]::msoTrue, [Microsoft.Office.Core.MsoTriState]::msoFalse, [Microsoft.Office.Core.MsoTriState]::msoFalse); $p.SaveAs($dst, 32); $p.Close() }} finally {{ $ppt.Quit() }}"
        )
        res = subprocess.run(["powershell", "-NoProfile", "-NonInteractive", "-Command", ps_cmd], capture_output=True, text=True)
        return target.exists()

    # PPTX -> TXT / MD / HTML text extraction
    if source_ext in ('pptx', 'ppsx'):
        from pptx import Presentation
        prs = Presentation(source)
        slides_text = []
        for idx, slide in enumerate(prs.slides, 1):
            slide_lines = [f"## Slide {idx}"]
            for shape in slide.shapes:
                if shape.has_text_frame:
                    for paragraph in shape.text_frame.paragraphs:
                        text = paragraph.text.strip()
                        if text:
                            slide_lines.append(text)
            if slide.has_notes_slide and slide.notes_slide.notes_text_frame:
                notes = slide.notes_slide.notes_text_frame.text.strip()
                if notes:
                    slide_lines.append(f"\n> Notes: {notes}")
            slides_text.append("\n".join(slide_lines))

        full_content = "\n\n---\n\n".join(slides_text)

        if target_ext in ('txt', 'md'):
            with open(target, 'w', encoding='utf-8') as f:
                f.write(full_content)
            return True
        elif target_ext == 'html':
            import html
            cards = []
            for s in slides_text:
                esc = html.escape(s).replace("\n", "<br>")
                cards.append(f"<div style='border:1px solid #ccc;padding:16px;margin:16px 0;border-radius:8px;'>{esc}</div>")
            page = f"<!DOCTYPE html><html><head><meta charset='utf-8'><title>{source.stem}</title><style>body{{font-family:sans-serif;max-width:800px;margin:2rem auto;}}</style></head><body><h1>{source.stem}</h1>{''.join(cards)}</body></html>"
            with open(target, 'w', encoding='utf-8') as f:
                f.write(page)
            return True

    return False

def merge_to_pdf(input_paths: list[Path], output_path: Path):
    from pypdf import PdfWriter
    from PIL import Image

    writer = PdfWriter()
    temp_files = []

    try:
        output_path.parent.mkdir(parents=True, exist_ok=True)
        for p in input_paths:
            if not p.exists(): continue
            ext = p.suffix.lower().lstrip('.')

            # 1. Existing PDF file
            if ext == 'pdf':
                writer.append(str(p.resolve()))

            # 2. Image files -> convert to temp PDF page
            elif ext in ('png', 'jpg', 'jpeg', 'webp', 'bmp', 'tiff', 'tif'):
                with Image.open(p) as img:
                    if img.mode != 'RGB':
                        img = img.convert('RGB')
                    tf = tempfile.NamedTemporaryFile(suffix='.pdf', delete=False)
                    temp_files.append(Path(tf.name))
                    tf.close()
                    img.save(tf.name)
                    writer.append(tf.name)

            # 3. PowerPoint files -> convert to temp PDF via COM
            elif ext in ('pptx', 'ppt', 'ppsx'):
                tf = tempfile.NamedTemporaryFile(suffix='.pdf', delete=False)
                temp_files.append(Path(tf.name))
                tf.close()
                if convert_presentation(p, Path(tf.name)) and Path(tf.name).exists():
                    writer.append(tf.name)

        with open(output_path, 'wb') as f:
            writer.write(f)
        return output_path.exists()
    finally:
        for tf in temp_files:
            try: tf.unlink(missing_ok=True)
            except: pass

def split_pdf(source_path: Path, output_dir: Path, out_format: str = 'pdf'):
    output_dir.mkdir(parents=True, exist_ok=True)
    stem = source_path.stem

    if out_format == 'pdf':
        from pypdf import PdfReader, PdfWriter
        reader = PdfReader(str(source_path.resolve()))
        for i, page in enumerate(reader.pages, 1):
            writer = PdfWriter()
            writer.add_page(page)
            out_file = output_dir / f"{stem}_page_{i:03d}.pdf"
            with open(out_file, 'wb') as f:
                writer.write(f)
        return True

    elif out_format in ('png', 'jpg', 'jpeg', 'webp'):
        import pypdfium2 as pdfium
        pdf = pdfium.PdfDocument(str(source_path.resolve()))
        ext = 'jpg' if out_format == 'jpeg' else out_format
        for i, page in enumerate(pdf, 1):
            image = page.render(scale=2).to_pil()
            if ext == 'jpg' and image.mode != 'RGB':
                image = image.convert('RGB')
            out_file = output_dir / f"{stem}_page_{i:03d}.{ext}"
            image.save(out_file)
        return True

    return False


def _parse_hex_rgba(hex_color: str, default_alpha: int = 255) -> tuple[int, int, int, int]:
    """Parse #RRGGBB or #AARRGGBB hex strings into RGBA byte tuples."""
    s = (hex_color or "#111827").strip().lstrip("#")
    if len(s) == 8:
        a = int(s[0:2], 16)
        r, g, b = int(s[2:4], 16), int(s[4:6], 16), int(s[6:8], 16)
        return r, g, b, a
    if len(s) == 6:
        r, g, b = int(s[0:2], 16), int(s[2:4], 16), int(s[4:6], 16)
        return r, g, b, default_alpha
    return 17, 24, 39, default_alpha


def _rotate_pil_cw(image, cw_deg: int):
    from PIL import Image
    rot = cw_deg % 360
    if rot == 90:
        return image.transpose(Image.Transpose.ROTATE_270)
    if rot == 180:
        return image.transpose(Image.Transpose.ROTATE_180)
    if rot == 270:
        return image.transpose(Image.Transpose.ROTATE_90)
    return image


def _rotate_norm_rect_cw(nx: float, ny: float, nw: float, nh: float, cw_deg: int) -> tuple[float, float, float, float]:
    rot = cw_deg % 360
    if rot == 90:
        return 1.0 - ny - nh, nx, nh, nw
    if rot == 180:
        return 1.0 - nx - nw, 1.0 - ny - nh, nw, nh
    if rot == 270:
        return ny, 1.0 - nx - nw, nh, nw
    return nx, ny, nw, nh


def pdf_info(source_path: Path, thumb_dir: Path) -> dict:
    """Inspect a PDF and generate crisp PNG thumbnails for all pages."""
    import pypdfium2 as pdfium
    thumb_dir.mkdir(parents=True, exist_ok=True)
    doc = pdfium.PdfDocument(str(source_path.resolve()))
    pages = []
    try:
        for i in range(len(doc)):
            page = doc[i]
            w_pt, h_pt = page.get_size()
            scale = max(0.2, min(1.0, 220.0 / max(1.0, float(w_pt))))
            bmp = page.render(scale=scale)
            img = bmp.to_pil()
            thumb_path = thumb_dir / f"thumb_{i:04d}.png"
            img.save(thumb_path, format="PNG")
            pages.append({
                "index": i,
                "widthPt": round(float(w_pt), 2),
                "heightPt": round(float(h_pt), 2),
                "thumbPath": str(thumb_path),
            })
        return {"status": "success", "pageCount": len(doc), "pages": pages}
    finally:
        doc.close()


def pdf_render_page(source_path: Path, page_idx: int, out_png: Path, text_json_path: Path | None, scale: float = 2.0, rotate_cw: int = 0) -> dict:
    """Render one PDF page at crisp DPI and extract selectable text line bounding boxes."""
    import pypdfium2 as pdfium
    out_png.parent.mkdir(parents=True, exist_ok=True)
    doc = pdfium.PdfDocument(str(source_path.resolve()))
    try:
        if page_idx < 0 or page_idx >= len(doc):
            raise ValueError(f"Page index {page_idx} out of range (0..{len(doc)-1}).")
        page = doc[page_idx]
        w_pt, h_pt = page.get_size()
        img = page.render(scale=scale).to_pil()
        img = _rotate_pil_cw(img, rotate_cw)
        img.save(out_png, format="PNG")

        text_boxes = []
        if text_json_path is not None:
            tp = page.get_textpage()
            rect_count = tp.count_rects()
            for r_i in range(rect_count):
                left, bottom, right, top = tp.get_rect(r_i)
                text = tp.get_text_bounded(left, bottom, right, top) or ""
                text = text.replace("\r", "").strip()
                if not text:
                    continue
                nx = max(0.0, min(1.0, left / max(1.0, w_pt)))
                nw = max(0.005, min(1.0 - nx, (right - left) / max(1.0, w_pt)))
                ny = max(0.0, min(1.0, 1.0 - (top / max(1.0, h_pt))))
                nh = max(0.008, min(1.0 - ny, (top - bottom) / max(1.0, h_pt)))
                nx, ny, nw, nh = _rotate_norm_rect_cw(nx, ny, nw, nh, rotate_cw)
                font_pt = max(8.0, min(48.0, (top - bottom) * 0.88))
                text_boxes.append({
                    "nx": round(nx, 5),
                    "ny": round(ny, 5),
                    "nw": round(nw, 5),
                    "nh": round(nh, 5),
                    "fontSize": round(font_pt, 1),
                    "text": text,
                })
            text_json_path.parent.mkdir(parents=True, exist_ok=True)
            with open(text_json_path, "w", encoding="utf-8") as tf:
                json.dump(text_boxes, tf)

        vis_w, vis_h = (h_pt, w_pt) if (rotate_cw % 180) != 0 else (w_pt, h_pt)
        return {
            "status": "success",
            "page": page_idx,
            "widthPt": round(float(vis_w), 2),
            "heightPt": round(float(vis_h), 2),
            "imagePath": str(out_png),
            "textCount": len(text_boxes),
        }
    finally:
        doc.close()


def pdf_apply_edits(source_path: Path, target_path: Path, edits_manifest_path: Path) -> dict:
    """Apply page ordering/rotation via pypdf and embed vector/image annotations via pypdfium2."""
    import ctypes
    from pypdf import PdfReader, PdfWriter
    import pypdfium2 as pdfium
    import pypdfium2.raw as raw
    from PIL import Image

    with open(edits_manifest_path, "r", encoding="utf-8") as mf:
        manifest = json.load(mf)

    page_specs = manifest.get("pages") or []
    if not page_specs:
        raise ValueError("Cannot save a PDF with zero pages.")

    reader = PdfReader(str(source_path.resolve()))
    writer = PdfWriter()

    for spec in page_specs:
        src_idx = int(spec["sourcePage"])
        if src_idx < 0 or src_idx >= len(reader.pages):
            continue
        out_page = writer.add_page(reader.pages[src_idx])
        rot_delta = int(spec.get("rotateDelta", 0)) % 360
        if rot_delta != 0:
            out_page.rotate(rot_delta)
        # Bake page /Rotate into upright content stream so PDFium edits align 1:1 with visual coordinates
        if int(out_page.get("/Rotate", 0) or 0) % 360 != 0:
            out_page.transfer_rotation_to_content()

    if len(writer.pages) == 0:
        raise ValueError("No valid source pages selected for output PDF.")

    tmp_pdf = Path(tempfile.NamedTemporaryFile(suffix=".pdf", delete=False).name)
    try:
        with open(tmp_pdf, "wb") as tf:
            writer.write(tf)

        doc = pdfium.PdfDocument(str(tmp_pdf))
        font_cache = {}
        try:
            def get_font(font_name: str):
                key = font_name or "Helvetica"
                if key not in font_cache:
                    font_cache[key] = raw.FPDFText_LoadStandardFont(doc.raw, key.encode("ascii", "ignore"))
                return font_cache[key]

            for out_idx, spec in enumerate(page_specs):
                if out_idx >= len(doc):
                    break
                edits = spec.get("edits") or []
                if not edits:
                    continue

                page = doc[out_idx]
                w_pt, h_pt = page.get_size()

                for item in edits:
                    etype = (item.get("type") or "").lower()
                    nx = float(item.get("nx", 0.0))
                    ny = float(item.get("ny", 0.0))
                    nw = float(item.get("nw", 0.0))
                    nh = float(item.get("nh", 0.0))
                    x = nx * w_pt
                    w = max(1.0, nw * w_pt)
                    h = max(1.0, nh * h_pt)
                    y = (1.0 - ny - nh) * h_pt

                    if etype in ("whiteout", "redact", "highlight", "rect"):
                        if etype == "whiteout":
                            r, g, b, a = _parse_hex_rgba(item.get("fill") or "#FFFFFF", 255)
                            do_fill, do_stroke = 1, 0
                        elif etype == "redact":
                            r, g, b, a = 12, 12, 14, 255
                            do_fill, do_stroke = 1, 0
                        elif etype == "highlight":
                            opacity = float(item.get("opacity", 0.36))
                            a = max(20, min(230, int(round(opacity * 255))))
                            r, g, b, _ = _parse_hex_rgba(item.get("color") or "#FACC15", a)
                            do_fill, do_stroke = 1, 0
                        else:
                            fill_hex = item.get("fill") or ""
                            do_fill = 1 if fill_hex else 0
                            do_stroke = 1
                            r, g, b, a = _parse_hex_rgba(fill_hex or "#FFFFFF", 0)

                        rect = raw.FPDFPageObj_CreateNewRect(x, y, w, h)
                        if do_fill:
                            raw.FPDFPageObj_SetFillColor(rect, r, g, b, a)
                        if do_stroke:
                            sr, sg, sb, sa = _parse_hex_rgba(item.get("color") or "#2563EB", 255)
                            raw.FPDFPageObj_SetStrokeColor(rect, sr, sg, sb, sa)
                            raw.FPDFPageObj_SetStrokeWidth(rect, float(item.get("strokeWidth", 2.0)))
                        raw.FPDFPath_SetDrawMode(rect, raw.FPDF_FILLMODE_WINDING if do_fill else 0, do_stroke)
                        raw.FPDFPage_InsertObject(page.raw, rect)

                    elif etype == "text":
                        text_val = (item.get("text") or "").replace("\r\n", "\n")
                        if not text_val.strip():
                            continue
                        font_size = max(6.0, min(96.0, float(item.get("fontSize", 14.0))))
                        font_family = item.get("fontFamily") or "Helvetica"
                        if item.get("bold") and font_family == "Helvetica":
                            font_family = "Helvetica-Bold"
                        elif item.get("italic") and font_family == "Helvetica":
                            font_family = "Helvetica-Oblique"
                        font = get_font(font_family)
                        r, g, b, a = _parse_hex_rgba(item.get("color") or "#111827", 255)
                        top_y = (1.0 - ny) * h_pt - font_size * 0.88
                        line_step = font_size * 1.22

                        for li, line in enumerate(text_val.split("\n")):
                            if not line:
                                continue
                            tobj = raw.FPDFPageObj_CreateTextObj(doc.raw, font, float(font_size))
                            buf = (ctypes.c_ushort * (len(line) + 1))(*[ord(ch) for ch in line], 0)
                            raw.FPDFText_SetText(tobj, buf)
                            raw.FPDFPageObj_SetFillColor(tobj, r, g, b, a)
                            raw.FPDFPageObj_Transform(tobj, 1, 0, 0, 1, x, top_y - li * line_step)
                            raw.FPDFPage_InsertObject(page.raw, tobj)

                    elif etype == "check":
                        r, g, b, a = _parse_hex_rgba(item.get("color") or "#16A34A", 255)
                        p1x, p1y = x + w * 0.12, y + h * 0.45
                        p2x, p2y = x + w * 0.42, y + h * 0.16
                        p3x, p3y = x + w * 0.88, y + h * 0.84
                        path = raw.FPDFPageObj_CreateNewPath(p1x, p1y)
                        raw.FPDFPath_LineTo(path, p2x, p2y)
                        raw.FPDFPath_LineTo(path, p3x, p3y)
                        raw.FPDFPageObj_SetStrokeColor(path, r, g, b, a)
                        raw.FPDFPageObj_SetStrokeWidth(path, max(1.5, float(item.get("strokeWidth", 2.5))))
                        raw.FPDFPath_SetDrawMode(path, 0, 1)
                        raw.FPDFPage_InsertObject(page.raw, path)

                    elif etype == "ink":
                        pts = item.get("points") or []
                        if len(pts) < 2:
                            continue
                        r, g, b, a = _parse_hex_rgba(item.get("color") or "#DC2626", 255)
                        x0, y0 = float(pts[0][0]) * w_pt, (1.0 - float(pts[0][1])) * h_pt
                        path = raw.FPDFPageObj_CreateNewPath(x0, y0)
                        for px, py in pts[1:]:
                            raw.FPDFPath_LineTo(path, float(px) * w_pt, (1.0 - float(py)) * h_pt)
                        raw.FPDFPageObj_SetStrokeColor(path, r, g, b, a)
                        raw.FPDFPageObj_SetStrokeWidth(path, max(1.0, float(item.get("strokeWidth", 2.5))))
                        raw.FPDFPath_SetDrawMode(path, 0, 1)
                        raw.FPDFPage_InsertObject(page.raw, path)

                    elif etype in ("image", "signature"):
                        img_path = Path(item.get("imagePath") or "")
                        if not img_path.exists():
                            continue
                        with Image.open(img_path) as pil_img:
                            if pil_img.mode != "RGBA":
                                pil_img = pil_img.convert("RGBA")
                            bmp = pdfium.PdfBitmap.from_pil(pil_img)
                            img_obj = raw.FPDFPageObj_NewImageObj(doc.raw)
                            raw.FPDFImageObj_SetBitmap(None, 0, img_obj, bmp.raw)
                            raw.FPDFImageObj_SetMatrix(img_obj, w, 0, 0, h, x, y)
                            raw.FPDFPage_InsertObject(page.raw, img_obj)

                raw.FPDFPage_GenerateContent(page.raw)

            target_path.parent.mkdir(parents=True, exist_ok=True)
            doc.save(str(target_path.resolve()))
            return {"status": "success", "target": str(target_path), "pageCount": len(doc)}
        finally:
            doc.close()
    finally:
        tmp_pdf.unlink(missing_ok=True)

def convert_document(source: Path, target: Path):
    source_ext = source.suffix.lower().lstrip('.')
    target_ext = target.suffix.lower().lstrip('.')
    
    target.parent.mkdir(parents=True, exist_ok=True)

    # PowerPoint handling
    if source_ext in ('pptx', 'ppt', 'ppsx'):
        return convert_presentation(source, target)

    # Word DOCX extraction
    if source_ext == 'docx':
        import docx
        doc = docx.Document(source)
        text_parts = [p.text for p in doc.paragraphs]
        content = "\n\n".join(text_parts)
        
        if target_ext in ('txt', 'md'):
            with open(target, 'w', encoding='utf-8') as f:
                f.write(content)
            return True
        elif target_ext == 'html':
            html_parts = [f"<p>{p.text}</p>" for p in doc.paragraphs if p.text]
            html = f"<!DOCTYPE html><html><head><meta charset='utf-8'><title>{source.stem}</title></head><body>{''.join(html_parts)}</body></html>"
            with open(target, 'w', encoding='utf-8') as f:
                f.write(html)
            return True

    # PDF extraction
    elif source_ext == 'pdf':
        try:
            import pdfplumber
            text_pages = []
            with pdfplumber.open(source) as pdf:
                for page in pdf.pages:
                    txt = page.extract_text()
                    if txt:
                        text_pages.append(txt)
            content = "\n\n--- Page Break ---\n\n".join(text_pages)
        except Exception:
            # Fallback to pypdfium2
            import pypdfium2 as pdfium
            pdf = pdfium.PdfDocument(source)
            text_pages = []
            for i in range(len(pdf)):
                page = pdf[i]
                textpage = page.get_textpage()
                text_pages.append(textpage.get_text_range())
            content = "\n\n--- Page Break ---\n\n".join(text_pages)

        if target_ext in ('txt', 'md'):
            with open(target, 'w', encoding='utf-8') as f:
                f.write(content)
            return True
        elif target_ext == 'html':
            escaped = content.replace('&', '&amp;').replace('<', '&lt;').replace('>', '&gt;')
            html = f"<!DOCTYPE html><html><head><meta charset='utf-8'><title>{source.stem}</title></head><body><pre>{escaped}</pre></body></html>"
            with open(target, 'w', encoding='utf-8') as f:
                f.write(html)
            return True

    # Markdown to HTML
    elif source_ext == 'md' and target_ext == 'html':
        with open(source, 'r', encoding='utf-8', errors='replace') as f:
            md_text = f.read()
        import html
        escaped = html.escape(md_text)
        page = f"<!DOCTYPE html><html><head><meta charset='utf-8'><title>{source.stem}</title><style>body{{font-family:sans-serif;max-width:800px;margin:2rem auto;line-height:1.6;}}</style></head><body><pre>{escaped}</pre></body></html>"
        with open(target, 'w', encoding='utf-8') as f:
            f.write(page)
        return True

    return False

def main():
    parser = argparse.ArgumentParser(description="FileForge Converter CLI")
    parser.add_argument("--source", help="Input source file path")
    parser.add_argument("--target", help="Output destination file path")
    parser.add_argument("--inputs", nargs="+", help="Multiple input files for batch merge")
    parser.add_argument("--action", choices=["convert", "merge-pdf", "split-pdf", "pdf-info", "pdf-render", "pdf-apply-edits"], default="convert", help="Action to perform")
    parser.add_argument("--split-format", choices=["pdf", "png", "jpg", "webp"], default="pdf", help="Format when splitting PDF")
    parser.add_argument("--quality", type=int, default=85, help="Image quality (1-100)")
    parser.add_argument("--width", type=int, default=None, help="Resize width")
    parser.add_argument("--height", type=int, default=None, help="Resize height")
    parser.add_argument("--page", type=int, default=0, help="Zero-based page index for pdf-render")
    parser.add_argument("--scale", type=float, default=2.0, help="Render scale for pdf-render")
    parser.add_argument("--rotate", type=int, default=0, help="Clockwise preview rotation (0, 90, 180, 270)")
    parser.add_argument("--text-out", help="Optional path to write extracted text boxes JSON")
    parser.add_argument("--edits-json", help="Path to PDF edit manifest JSON")

    args = parser.parse_args()

    # PDF EDITOR ACTIONS
    try:
        if args.action == "pdf-info":
            if not args.source or not args.target:
                sys.stderr.write("Error: --source and --target (thumbnail dir) are required for pdf-info.\n")
                sys.exit(1)
            print(json.dumps(pdf_info(Path(args.source), Path(args.target))))
            sys.exit(0)

        if args.action == "pdf-render":
            if not args.source or not args.target:
                sys.stderr.write("Error: --source and --target (png path) are required for pdf-render.\n")
                sys.exit(1)
            text_out = Path(args.text_out) if args.text_out else None
            print(json.dumps(pdf_render_page(Path(args.source), args.page, Path(args.target), text_out, scale=args.scale, rotate_cw=args.rotate)))
            sys.exit(0)

        if args.action == "pdf-apply-edits":
            if not args.source or not args.target or not args.edits_json:
                sys.stderr.write("Error: --source, --target, and --edits-json are required for pdf-apply-edits.\n")
                sys.exit(1)
            print(json.dumps(pdf_apply_edits(Path(args.source), Path(args.target), Path(args.edits_json))))
            sys.exit(0)
    except Exception as e:
        sys.stderr.write(f"PDF Editor Error: {str(e)}\n")
        sys.exit(3)

    # ACTION 1: Merge to PDF
    if args.action == "merge-pdf" or args.inputs:
        if not args.inputs or not args.target:
            sys.stderr.write("Error: --inputs and --target are required for merge-pdf.\n")
            sys.exit(1)
        input_paths = [Path(p) for p in args.inputs]
        target_path = Path(args.target)
        ok = merge_to_pdf(input_paths, target_path)
        if ok:
            print(json.dumps({"status": "success", "action": "merge-pdf", "target": str(target_path)}))
            sys.exit(0)
        else:
            sys.stderr.write("Failed to merge files into PDF.\n")
            sys.exit(2)

    # ACTION 2: Split PDF
    if args.action == "split-pdf":
        if not args.source or not args.target:
            sys.stderr.write("Error: --source and --target are required for split-pdf.\n")
            sys.exit(1)
        source_path = Path(args.source)
        target_dir = Path(args.target)
        ok = split_pdf(source_path, target_dir, out_format=args.split_format)
        if ok:
            print(json.dumps({"status": "success", "action": "split-pdf", "target_dir": str(target_dir)}))
            sys.exit(0)
        else:
            sys.stderr.write(f"Failed to split PDF {source_path}.\n")
            sys.exit(2)

    # ACTION 3: Standard single conversion
    if not args.source or not args.target:
        sys.stderr.write("Error: --source and --target are required.\n")
        sys.exit(1)

    source = Path(args.source)
    target = Path(args.target)

    if not source.exists():
        sys.stderr.write(f"Error: Source file '{source}' does not exist.\n")
        sys.exit(1)

    src_ext = source.suffix.lower().lstrip('.')
    tgt_ext = target.suffix.lower().lstrip('.')

    image_exts = {'png', 'jpg', 'jpeg', 'webp', 'bmp', 'ico', 'tiff', 'tif', 'gif'}
    excel_exts = {'xlsx', 'csv', 'tsv'}

    try:
        if src_ext in image_exts and tgt_ext in image_exts | {'pdf'}:
            ok = convert_image(source, target, quality=args.quality, width=args.width, height=args.height)
        elif (src_ext in excel_exts and tgt_ext in excel_exts | {'json'}) or (src_ext == 'xlsx' and tgt_ext in ('csv', 'tsv', 'json')):
            ok = convert_excel(source, target)
        else:
            ok = convert_document(source, target)

        if ok:
            print(json.dumps({"status": "success", "source": str(source), "target": str(target)}))
            sys.exit(0)
        else:
            sys.stderr.write(f"Conversion from {src_ext} to {tgt_ext} not supported by Python bridge.\n")
            sys.exit(2)
    except Exception as e:
        sys.stderr.write(f"Error: {str(e)}\n")
        sys.exit(3)

if __name__ == "__main__":
    main()
