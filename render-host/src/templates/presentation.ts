import type React from "react";
import type { CaptionAppearance, CaptionPreset, EditPlanV5, EditPlanV6 } from "../contracts.js";

type Palette = EditPlanV5["presentation"]["palette"];
type CaptionLayout = EditPlanV5["presentation"]["captions"]["layout"];
type TransitionKind = EditPlanV5["presentation"]["transition"]["kind"];
type CaptionTokenV6 = EditPlanV6["styleExecution"]["captionTokens"][number];
type TransitionV6 = EditPlanV6["styleExecution"]["transitions"][number];
type MotionKeyframeV6 = EditPlanV6["styleExecution"]["shots"][number]["motionKeyframes"][number];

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

export function fontFamilyForPreset(fontPreset: EditPlanV6["presentation"]["fontPreset"]): string {
  return fontPreset;
}

export function captionAppearancePresentation(appearance: CaptionAppearance, width: number, height: number, outputFraction = 0): React.CSSProperties {
  const recipe = appearance.recipe;
  const area = appearance.placements?.find(item => outputFraction >= item.startFraction && outputFraction < item.endFraction) ?? recipe;
  const color = recipe.backgroundRgb;
  const rgb = [1, 3, 5].map(offset => Number.parseInt(color.slice(offset, offset + 2), 16));
  const stroke = appearance.borderWidthHeightFraction * height;
  return {
    position: "absolute", left: area.leftFraction * width, top: area.topFraction * height,
    width: area.widthFraction * width, height: area.heightFraction * height,
    right: "auto", bottom: "auto", padding: 0, borderRadius: 0, border: "none", boxSizing: "border-box",
    fontSize: recipe.fontSizeHeightFraction * height,
    fontFamily: appearance.fontPreset === "RobotoCondensed" ? "Roboto Condensed" : appearance.fontPreset === "PTSerif" ? "PT Serif" : appearance.fontPreset,
    fontStyle: appearance.italic ? "italic" : "normal",
    fontWeight: recipe.weight === "Bold" ? 700 : recipe.weight === "Medium" ? 500 : 400,
    color: recipe.foregroundRgb, textAlign: "center", lineHeight: 1.15,
    backgroundColor: `rgba(${rgb.join(",")},${recipe.backgroundOpacityFraction})`,
    WebkitTextStroke: recipe.border === "Outline" ? `${stroke}px ${color}` : "0px transparent",
    textShadow: recipe.border === "Shadow" ? `${stroke}px ${stroke}px ${stroke * 2}px ${color}` : "none",
    paintOrder: "stroke fill", textTransform: recipe.casing === "Uppercase" ? "uppercase" : "none",
    WebkitLineClamp: recipe.maximumLines, overflow: "hidden",
  };
}

export function captionTokenPresentation(
  token: CaptionTokenV6,
  width: number,
  height: number,
): React.CSSProperties {
  const textTransform = token.casing === "upper"
    ? "uppercase"
    : token.casing === "lower"
      ? "lowercase"
      : token.casing === "title"
        ? "capitalize"
        : "none";
  return {
    top: token.bbox.y * height,
    bottom: "auto",
    left: token.bbox.x * width,
    right: "auto",
    width: token.bbox.width * width,
    height: token.bbox.height * height,
    minHeight: 0,
    boxSizing: "border-box",
    display: "block",
    transform: "none",
    fontSize: token.relativeSize * height,
    textTransform,
  };
}

export function motionAtFrame(
  keyframes: readonly MotionKeyframeV6[],
  frame: number,
): { scale: number; panX: number; panY: number } {
  if (keyframes.length === 0) return { scale: 1, panX: 0, panY: 0 };
  const rightIndex = keyframes.findIndex((keyframe) => keyframe.outputFrame >= frame);
  if (rightIndex <= 0) {
    const keyframe = rightIndex === 0 ? keyframes[0] : keyframes[keyframes.length - 1];
    return { scale: keyframe.scale, panX: keyframe.panX, panY: keyframe.panY };
  }
  const left = keyframes[rightIndex - 1];
  const right = keyframes[rightIndex];
  const rawProgress = (frame - left.outputFrame) / Math.max(1, right.outputFrame - left.outputFrame);
  const progress = right.easing === "ease-in-out"
    ? rawProgress * rawProgress * (3 - 2 * rawProgress)
    : rawProgress;
  return {
    scale: left.scale + (right.scale - left.scale) * progress,
    panX: left.panX + (right.panX - left.panX) * progress,
    panY: left.panY + (right.panY - left.panY) * progress,
  };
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

export function transitionPresentationV6(
  transition: TransitionV6,
  frame: number,
): { outgoing: React.CSSProperties; incoming: React.CSSProperties; backgroundColor?: string } | null {
  if (transition.kind === "cut" || transition.durationFrames <= 0) return null;
  const startFrame = transition.boundaryFrame - transition.durationFrames;
  if (frame < startFrame || frame >= transition.boundaryFrame) return null;
  const progress = transition.durationFrames === 1
    ? 1
    : (frame - startFrame) / (transition.durationFrames - 1);
  if (transition.kind === "dissolve") {
    return { outgoing: {}, incoming: { opacity: progress } };
  }
  if (transition.kind === "fade") {
    return {
      outgoing: { opacity: 1 - Math.min(1, progress * 2) },
      incoming: { opacity: Math.max(0, progress * 2 - 1) },
      backgroundColor: "#000000",
    };
  }

  const hidden = (1 - progress) * 100;
  const clipPath = transition.direction === "left"
    ? `inset(0 ${hidden}% 0 0)`
    : transition.direction === "right"
      ? `inset(0 0 0 ${hidden}%)`
      : transition.direction === "up"
        ? `inset(0 0 ${hidden}% 0)`
        : `inset(${hidden}% 0 0 0)`;
  return { outgoing: {}, incoming: { clipPath } };
}

export function presentationZoomScale(cropZoom: number, amount: number): number {
  return cropZoom * (1 + Math.max(0, Math.min(0.25, amount)));
}
