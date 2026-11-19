import json
import sys
from pathlib import Path

sys.stdout.reconfigure(encoding="utf-8")
sys.stderr.reconfigure(encoding="utf-8")

ADDON_ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ADDON_ROOT / "python"))

import pymupdf as fitz
import numpy as np
from PIL import Image
from rapidocr_onnxruntime import RapidOCR

engine = RapidOCR()


def recognize(image):
    rgb = image.convert("RGB")
    result, _ = engine(np.array(rgb))
    lines = []
    for item in result or []:
        if len(item) < 2:
            continue
        text = str(item[1]).strip()
        if text:
            lines.append(text)
    return "\n".join(lines).strip()


def main():
    request = json.load(sys.stdin)
    path = Path(request["path"])
    kind = request.get("kind", "image")
    max_pages = min(100, max(1, int(request.get("maxPages", 100))))
    dpi = min(240, max(120, int(request.get("dpi", 170))))
    fragments = []

    if kind == "image":
        with Image.open(path) as image:
            text = recognize(image)
        if text:
            fragments.append({"locator": "image.ocr1", "kind": "image_ocr", "meta": "1", "text": text})
    else:
        requested = {int(p) for p in request.get("pages", [])}
        with fitz.open(path) as document:
            pages = sorted(requested) if requested else list(range(1, len(document) + 1))
            for page_number in pages[:max_pages]:
                if page_number < 1 or page_number > len(document):
                    continue
                page = document[page_number - 1]
                pixmap = page.get_pixmap(matrix=fitz.Matrix(dpi / 72, dpi / 72), alpha=False)
                with Image.open(__import__("io").BytesIO(pixmap.tobytes("png"))) as image:
                    text = recognize(image)
                if text:
                    fragments.append({"locator": f"pdf.p{page_number}", "kind": "pdf_page", "meta": str(page_number), "text": text})

    print(json.dumps({"ok": True, "engine": "rapidocr_onnxruntime", "fragments": fragments}, ensure_ascii=False))


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        print(json.dumps({"ok": False, "error": f"{type(exc).__name__}: {exc}"}, ensure_ascii=False))
        sys.exit(2)
