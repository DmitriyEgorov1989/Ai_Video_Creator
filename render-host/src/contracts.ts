export type CropPreset = "fit" | "centerCrop";
export type CaptionPreset = "none" | "minimal" | "emphasis";
export type ColorTheme = "light" | "dark";

export interface OutputRange {
  startFrame: number;
  endFrame: number;
}

export interface SourceTimeRange {
  startMicroseconds: number;
  endMicroseconds: number;
}

export interface SourceMapping {
  originalAssetId: string;
  original: SourceTimeRange;
  masterAssetId: string;
  master: SourceTimeRange;
}

export interface VideoClip {
  segmentId: string;
  mapping: SourceMapping;
  output: OutputRange;
  crop: CropPreset;
}

export interface Caption {
  text: string;
  output: OutputRange;
}

export interface EditPlan {
  schemaVersion: 1;
  jobId: string;
  variantId: string;
  revisionId: string;
  analysisRevisionId: string;
  seed: number;
  output: {
    width: number;
    height: number;
    frameRate: { numerator: number; denominator: number };
    durationFrames: number;
  };
  template: "dynamic";
  templateProps: {
    captions: CaptionPreset;
    theme: ColorTheme;
    title?: string | null;
  };
  video: { clips: VideoClip[] };
  audio: {
    sourceClips: Array<{ segmentId: string; output: OutputRange; gain: number }>;
    musicClips: [];
  };
  captions: { items: Caption[] };
  overlays: { items: Array<{ type: "text"; text: string; output: OutputRange }> };
}

export interface EditPlanV2 {
  schemaVersion: 2;
  jobId: string;
  variantId: string;
  revisionId: string;
  analysisRevisionId: string;
  output: { width: number; height: number; frameRate: { numerator: number; denominator: number }; durationFrames: number };
  source: { originalAssetId: string; masterAssetId: string };
  video: { clips: Array<{ sourceAssetId: string; source: SourceTimeRange; master: SourceTimeRange; output: OutputRange; crop: { preset: "fit" | "fill"; focalX: number; focalY: number; zoom: number; fallback?: "fit" | "center"; keyframes?: Array<{ outputFrame: number; focalX: number; focalY: number; zoom: number }> }; effects: string[] }> };
  effects: Array<{
    id?: string;
    type: "speed" | "transition" | "blur" | "dynamicZoom" | "textHighlight" | "visualTransition";
    output?: OutputRange;
    sourceSkillId?: string;
    parameters: { rate?: number; kind?: "cut" | "crossfade" | "dipToBlack"; durationFrames?: number; amount?: number };
  }>;
  captions: {
    words: Array<{ text: string; output: OutputRange }>;
    groups?: Array<{
      text: string;
      words: Array<{ text: string; output: OutputRange }>;
      output: OutputRange;
      maxLines: 1 | 2;
      highlight: "none" | "activeWord";
      animation: "none" | "fade";
      placement: "bottomSafe";
    }>;
  };
  audio: { sourceGain: number; targetLoudnessLufs?: number; truePeakDbtp?: number; fadeInFrames?: number; fadeOutFrames?: number; denoise?: boolean; musicAssetId?: string | null; musicGain?: number; ducking?: number };
  skills: Array<{ id: string; version: string; status: "applied" | "skipped" | "rejected" }>;
  profile?: "instagram-reels";
  style?: { requested: "auto" | "expert-clean" | "dynamic-viral" | "cinematic" | "premium-ads"; resolved: "expert-clean" | "dynamic-viral" | "cinematic" | "premium-ads" };
}

export interface EditPlanSourceV3 {
  originalAssetId: string;
  masterAssetId: string;
  durationMicroseconds: number;
}

export type EditPlanV3 = Omit<EditPlanV2, "schemaVersion" | "source"> & {
  schemaVersion: 3;
  sources: EditPlanSourceV3[];
};

export type EditPlanV4 = Omit<EditPlanV3, "schemaVersion" | "skills"> & {
  schemaVersion: 4;
  skills: Array<{
    id: string;
    version: string;
    status: "applied" | "skipped" | "unavailable";
    reasons: Array<{ code: string; message: string }>;
  }>;
};

export type EditPlanV5 = Omit<EditPlanV4, "schemaVersion"> & {
  schemaVersion: 5;
  styleProfile: {
    id: string;
    revisionId: string;
    fingerprint: string;
    provenance: Array<{ analyzerId: string; analyzerVersion: string; referenceSha256: string }>;
  };
  presentation: {
    palette: "Neutral" | "Warm" | "Cool" | "Vibrant" | "Muted";
    captions: { layout: "None" | "LowerThird" | "Center" | "FullFrame"; preset: CaptionPreset };
    transition: { kind: "Cut" | "Dissolve" | "Fade" | "Wipe"; durationFrames: number };
    zoom: { amount: number };
  };
};

export type MotionPresetV6 = "static" | "subtle-pan" | "subtle-zoom" | "subtle-zoom-pan";
export type MotionEasingV6 = "linear" | "ease-in-out";

export interface CaptionAppearance {
  ownerApproval?: {previewSha256: string; approvedAt: string};
  recipe: {
    leftFraction: number; topFraction: number; widthFraction: number; heightFraction: number;
    fontSizeHeightFraction: number; weight: "Regular" | "Medium" | "Bold";
    foregroundRgb: string; backgroundRgb: string; backgroundOpacityFraction: number;
    border: "None" | "Outline" | "Shadow"; casing: "AsSpoken" | "Uppercase";
    animation: "None" | "Fade" | "WordByWord"; maximumLines: 1 | 2;
  };
  fontPreset: "Inter" | "Montserrat" | "RobotoCondensed" | "PTSerif";
  highlight: "None" | "ActiveWord"; highlightRgb: string;
  borderWidthHeightFraction: number; confidenceFraction: number; fontIsApproximate: boolean;
  italic?: boolean;
  placements?: Array<{startFraction: number; endFraction: number; leftFraction: number; topFraction: number; widthFraction: number; heightFraction: number}>;
}

export type EditPlanV7 = Omit<EditPlanV6, "schemaVersion"> & {schemaVersion: 7; captionAppearance: CaptionAppearance};

export type EditPlanV6 = Omit<EditPlanV5, "schemaVersion" | "presentation"> & {
  schemaVersion: 6;
  presentation: EditPlanV5["presentation"] & { fontPreset: "Inter" };
  styleExecution: {
    projectionVersion: 1;
    recipeIdentity: string;
    hardCutFrames: number[];
    shots: Array<{
      output: OutputRange;
      motionPreset: MotionPresetV6;
      motionKeyframes: Array<{
        outputFrame: number;
        scale: number;
        panX: number;
        panY: number;
        easing: MotionEasingV6;
      }>;
    }>;
    transitions: Array<{
      boundaryFrame: number;
      kind: "cut" | "dissolve" | "fade" | "wipe";
      durationFrames: number;
      direction: "none" | "left" | "right" | "up" | "down";
    }>;
    captionTokens: Array<{
      output: OutputRange;
      bbox: {x: number; y: number; width: number; height: number};
      relativeSize: number;
      band: "upper" | "middle" | "lower";
      casing: "as-spoken" | "upper" | "lower" | "title";
    }>;
    fallbackReasons: Array<{code: string; message: string}>;
  };
};

export interface RenderAsset {
  id: string;
  path: string;
  frameRate?: { numerator: number; denominator: number } | null;
}

export interface RenderRequestV1 {
  schemaVersion: 1;
  jobId: string;
  variantId: string;
  plan: EditPlan | EditPlanV2;
  assets: RenderAsset[];
  outputPath: string;
  encoding: {
    videoBitrateBitsPerSecond: number;
    audioBitrateBitsPerSecond: number;
  };
}

export interface RenderSourceAssetV2 {
  sourceAssetId: string;
  videoPath: string;
  audioPath?: string | null;
  frameRate: { numerator: number; denominator: number };
}

export interface RenderRequestV2 {
  schemaVersion: 2;
  jobId: string;
  variantId: string;
  plan: EditPlanV3 | EditPlanV4 | EditPlanV5 | EditPlanV6 | EditPlanV7;
  assets: RenderSourceAssetV2[];
  outputPath: string;
  encoding: {
    videoBitrateBitsPerSecond: number;
    audioBitrateBitsPerSecond: number;
  };
}

export type RenderRequest = RenderRequestV1 | RenderRequestV2;

export interface ProgressEvent {
  type: "progress";
  stage: string;
  percent: number;
}

export interface CompletedEvent {
  type: "completed";
  outputPath: string;
  durationFrames: number;
}

export interface FailedEvent {
  type: "failed";
  code: string;
  message: string;
}

export type RenderEvent = ProgressEvent | CompletedEvent | FailedEvent;
