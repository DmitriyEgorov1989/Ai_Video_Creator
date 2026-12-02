"""Извлекает безопасные агрегированные CV-признаки; stdout содержит только JSON V1."""

import argparse
import json
from pathlib import Path
import sys


def read_ppm(path):
    raw = path.read_bytes()
    header = []
    offset = 0
    while len(header) < 4:
        while offset < len(raw) and raw[offset] in b" \t\r\n":
            offset += 1
        start = offset
        while offset < len(raw) and raw[offset] not in b" \t\r\n":
            offset += 1
        if start == offset:
            raise ValueError("PPM header is incomplete.")
        header.append(raw[start:offset])
    if offset >= len(raw) or raw[offset] not in b" \t\r\n":
        raise ValueError("PPM header has no payload separator.")
    if raw[offset:offset + 2] == b"\r\n":
        offset += 2
    else:
        offset += 1
    if header[0] != b"P6" or header[3] != b"255":
        raise ValueError("Only binary PPM P6 with max value 255 is supported.")
    width = int(header[1])
    height = int(header[2])
    pixels = raw[offset:]
    if width <= 0 or height <= 0 or len(pixels) != width * height * 3:
        raise ValueError("PPM dimensions do not match pixel data.")
    return width, height, pixels


def classify(frames, hard_cut_count):
    red = green = blue = pixel_count = edge_count = edge_pairs = 0
    for width, height, pixels in frames:
        previous = None
        for offset in range(0, len(pixels), 3):
            r, g, b = pixels[offset:offset + 3]
            red += r
            green += g
            blue += b
            pixel_count += 1
            luminance = (54 * r + 183 * g + 19 * b) // 256
            if previous is not None:
                edge_pairs += 1
                if abs(luminance - previous) >= 35:
                    edge_count += 1
            previous = luminance

    averages = (red / pixel_count, green / pixel_count, blue / pixel_count)
    brightness = 0.2126 * averages[0] + 0.7152 * averages[1] + 0.0722 * averages[2]
    spread = max(averages) - min(averages)
    if spread >= 65:
        palette = "Vibrant"
    elif spread <= 20:
        palette = "Muted" if brightness < 105 else "Neutral"
    elif averages[0] - averages[2] >= 15:
        palette = "Warm"
    elif averages[2] - averages[0] >= 15:
        palette = "Cool"
    else:
        palette = "Neutral"

    exposure = "Dark" if brightness < 85 else "Bright" if brightness > 170 else "Balanced"
    edge_fraction = edge_count / edge_pairs if edge_pairs else 0
    captions = "None" if edge_fraction < 0.01 else "Unknown"
    return {
        "schemaVersion": 1,
        "analyzerVersion": "1.0.0",
        "palette": {"value": palette, "confidenceFraction": 0.8},
        "exposure": {"value": exposure, "confidenceFraction": 0.8},
        "captions": {
            "value": captions,
            "confidenceFraction": 1.0 if captions == "None" else 0.0,
        },
        "transitions": {
            "value": "Cut" if hard_cut_count > 0 else "Unknown",
            "confidenceFraction": 1.0 if hard_cut_count > 0 else 0.0,
        },
    }


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--frame", action="append", required=True, type=Path)
    parser.add_argument("--hard-cut-count", required=True, type=int)
    arguments = parser.parse_args()
    try:
        if arguments.hard_cut_count < 0:
            raise ValueError("Hard cut count cannot be negative.")
        for frame in arguments.frame:
            if ".." in frame.parts or not frame.is_file():
                raise ValueError("Frame path must identify an existing file without traversal.")
        document = classify([read_ppm(frame) for frame in arguments.frame], arguments.hard_cut_count)
    except (OSError, ValueError) as error:
        print(f"style_cv.invalid_input: {type(error).__name__}: {error}", file=sys.stderr)
        return 2
    print(json.dumps(document, separators=(",", ":")))
    return 0


if __name__ == "__main__":
    sys.exit(main())
