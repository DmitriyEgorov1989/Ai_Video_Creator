import type React from "react";
import type { CaptionPreset, EditPlanV5 } from "../contracts.js";

type Palette = EditPlanV5["presentation"]["palette"];
type CaptionLayout = EditPlanV5["presentation"]["captions"]["layout"];
type TransitionKind = EditPlanV5["presentation"]["transition"]["kind"];

export interface PaletteTokens {
  background: string;
  text: string;
  accent: string;
}

const palettes: Record<Palette, PaletteTokens> = {
  Neutral: { background: "#111318", text: "#f7f7f5", accent: "#c7ccd4" },
  Warm: { background: "#24150f", text: "#fff4e8", accent: "#ff9b54" },
  Cool: { background: "#0c1826", text: "#edf7ff", accent: "#61b8ff" },
  Vibrant: { background: "#210b38", text: "#fff4ff", accent: "#ff4fd8" },
  Muted: { background: "#1b211d", text: "#edf0e9", accent: "#94a58f" },
};

export function paletteTokens(palette: Palette): PaletteTokens {
  return palettes[palette];
}

export function captionPresentation(
  layout: CaptionLayout,
  preset: CaptionPreset,
  colors: PaletteTokens,
): React.CSSProperties | null {
  if (layout === "None" || preset === "none") return null;

  const layoutStyle: Record<Exclude<CaptionLayout, "None">, React.CSSProperties> = {
    LowerThird: { bottom: 160, left: 48, right: 48 },
    Center: { top: "50%", bottom: "auto", left: 48, right: 48, transform: "translateY(-50%)" },
    FullFrame: { top: 36, bottom: 36, left: 36, right: 36, display: "flex", alignItems: "center", justifyContent: "center" },
  };
  const presetStyle: Record<Exclude<CaptionPreset, "none">, React.CSSProperties> = {
    minimal: {
      padding: "14px 20px",
      fontSize: 44,
      fontWeight: 600,
      backgroundColor: "rgba(0,0,0,0.58)",
      borderColor: "transparent",
      borderStyle: "solid",
      borderWidth: 2,
    },
    emphasis: {
      padding: "24px 28px",
      fontSize: 58,
      fontWeight: 800,
      backgroundColor: "rgba(0,0,0,0.78)",
      borderColor: colors.accent,
      borderStyle: "solid",
      borderWidth: 4,
    },
  };

  return {
    position: "absolute",
    textAlign: "center",
    borderRadius: 18,
    color: colors.text,
    overflow: "hidden",
    ...layoutStyle[layout],
    ...presetStyle[preset],
  };
}

export function transitionPresentation(
  kind: TransitionKind,
  localFrame: number,
  durationFrames: number,
  colors: PaletteTokens,
): React.CSSProperties | null {
  if (kind === "Cut" || durationFrames <= 0) return null;

  const progress = Math.max(0, Math.min(1, localFrame / Math.max(1, durationFrames - 1)));
  if (kind === "Dissolve") {
    return { backgroundColor: colors.accent, opacity: (1 - progress) * 0.42 };
  }
  if (kind === "Fade") {
    return { backgroundColor: "#000000", opacity: 1 - progress };
  }
  return {
    backgroundColor: colors.background,
    clipPath: `inset(0 ${progress * 100}% 0 0)`,
    transform: `translateX(${progress * -100}%)`,
  };
}

export function presentationZoomScale(cropZoom: number, amount: number): number {
  return cropZoom * (1 + Math.max(0, Math.min(0.25, amount)));
}
