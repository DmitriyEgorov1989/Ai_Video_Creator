import React from "react";
import { AbsoluteFill, Audio, interpolate, OffthreadVideo, Sequence, useCurrentFrame, useVideoConfig } from "remotion";
import type { Caption, EditPlan, EditPlanV2, EditPlanV3, EditPlanV4, EditPlanV5, EditPlanV6, OutputRange, RenderRequest, SourceMapping, SourceTimeRange } from "../contracts.js";
import { captionPresentation, paletteTokens, presentationZoomScale, transitionPresentation } from "./presentation.js";

type V1Clip = EditPlan["video"]["clips"][number];
type V2Clip = EditPlanV2["video"]["clips"][number];
type ModernPlan = EditPlanV2 | EditPlanV3 | EditPlanV4 | EditPlanV5 | EditPlanV6;
type V2CaptionWord = EditPlanV2["captions"]["words"][number];
type V2CaptionGroup = NonNullable<EditPlanV2["captions"]["groups"]>[number];

function isModern(plan: EditPlan | ModernPlan): plan is ModernPlan {
  return plan.schemaVersion === 2 || plan.schemaVersion === 3 || plan.schemaVersion === 4 || plan.schemaVersion === 5 || plan.schemaVersion === 6;
}

function isV5(plan: EditPlan | ModernPlan): plan is EditPlanV5 | EditPlanV6 {
  return plan.schemaVersion === 5 || plan.schemaVersion === 6;
}

function isV6(plan: EditPlan | ModernPlan): plan is EditPlanV6 {
  return plan.schemaVersion === 6;
}

function isCaptionGroup(caption: Caption | V2CaptionWord | V2CaptionGroup): caption is V2CaptionGroup {
  return "words" in caption;
}

function clipAsset(clip: V1Clip | V2Clip, request: RenderRequest): { path: string } | undefined {
  const assetId = "mapping" in clip ? clip.mapping.masterAssetId : clip.sourceAssetId;
  if (request.schemaVersion === 2) {
    const asset = request.assets.find((item) => item.sourceAssetId === assetId);
    return asset ? { path: asset.videoPath } : undefined;
  }
  const asset = request.assets.find((item) => item.id === assetId);
  if (!asset) return undefined;
  return { path: asset.path };
}

function clipSource(clip: V1Clip | V2Clip): SourceTimeRange {
  return "mapping" in clip ? clip.mapping.master : clip.master;
}

function activeEffect(plan: ModernPlan, type: EditPlanV2["effects"][number]["type"], frame: number) {
  return plan.effects.find((effect) => effect.type === type
    && effect.output
    && frame >= effect.output.startFrame
    && frame < effect.output.endFrame);
}

function clipStyle(clip: V1Clip | V2Clip, width: number, height: number, frame: number, plan: EditPlan | ModernPlan): React.CSSProperties {
  if ("mapping" in clip) {
    return { width, height, objectFit: clip.crop === "fit" ? "contain" : "cover" };
  }

  const crop = resolveCrop(clip, frame);
  const styleMotion = isV6(plan) ? resolveStyleMotion(plan, frame) : {scale: 1, panX: 0, panY: 0};
  const zoomEffect = isModern(plan) ? activeEffect(plan, "dynamicZoom", frame) : undefined;
  const effectProgress = zoomEffect?.output
    ? (frame - zoomEffect.output.startFrame) / Math.max(1, zoomEffect.output.endFrame - zoomEffect.output.startFrame - 1)
    : 0;
  const cropZoom = crop.zoom * (1 + (zoomEffect?.parameters.amount ?? 0) * effectProgress);
  const zoom = (isV5(plan) ? presentationZoomScale(cropZoom, plan.presentation.zoom.amount) : cropZoom) * styleMotion.scale;
  const focalX = Math.max(0, Math.min(1, crop.focalX + styleMotion.panX));
  const focalY = Math.max(0, Math.min(1, crop.focalY + styleMotion.panY));
  return {
    width,
    height,
    objectFit: clip.crop.preset === "fit" ? "contain" : "cover",
    objectPosition: `${focalX * 100}% ${focalY * 100}%`,
    transform: zoom === 1 ? undefined : `scale(${zoom})`,
    transformOrigin: `${focalX * 100}% ${focalY * 100}%`,
  };
}

function resolveStyleMotion(plan: EditPlanV6, frame: number): {scale: number; panX: number; panY: number} {
  const shot = plan.styleExecution.shots.find((item) => frame >= item.output.startFrame && frame < item.output.endFrame);
  const keyframes = shot?.motionKeyframes;
  if (!keyframes?.length) return {scale: 1, panX: 0, panY: 0};
  const rightIndex = keyframes.findIndex((keyframe) => keyframe.outputFrame >= frame);
  if (rightIndex <= 0) return rightIndex === 0 ? keyframes[0] : keyframes[keyframes.length - 1];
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

function wipeClipPath(direction: EditPlanV6["styleExecution"]["transitions"][number]["direction"], progress: number): string | undefined {
  const hidden = (1 - progress) * 100;
  switch (direction) {
    case "left": return `inset(0 ${hidden}% 0 0)`;
    case "right": return `inset(0 0 0 ${hidden}%)`;
    case "up": return `inset(0 0 ${hidden}% 0)`;
    case "down": return `inset(${hidden}% 0 0 0)`;
    default: return undefined;
  }
}

function resolveCrop(clip: V2Clip, frame: number): { focalX: number; focalY: number; zoom: number } {
  const keyframes = clip.crop.keyframes;
  if (!keyframes?.length) return clip.crop;
  const rightIndex = keyframes.findIndex((keyframe) => keyframe.outputFrame >= frame);
  if (rightIndex <= 0) return rightIndex === 0 ? keyframes[0] : keyframes[keyframes.length - 1];
  const left = keyframes[rightIndex - 1];
  const right = keyframes[rightIndex];
  return {
    focalX: interpolate(frame, [left.outputFrame, right.outputFrame], [left.focalX, right.focalX]),
    focalY: interpolate(frame, [left.outputFrame, right.outputFrame], [left.focalY, right.focalY]),
    zoom: interpolate(frame, [left.outputFrame, right.outputFrame], [left.zoom, right.zoom]),
  };
}

export function sourceTimestampToCompositionFrame(startMicroseconds: number, compositionFps: number): number {
  return Math.max(0, Math.round(startMicroseconds * compositionFps / 1_000_000));
}

function sourceStartFrame(mapping: SourceMapping, compositionFps: number): number {
  return sourceTimestampToCompositionFrame(mapping.master.startMicroseconds, compositionFps);
}

export const DynamicComposition: React.FC<RenderRequest> = ({ plan, assets }) => {
  const frame = useCurrentFrame();
  const { width, height, fps } = useVideoConfig();
  const clip = plan.video.clips.find((item) => frame >= item.output.startFrame && frame < item.output.endFrame) as V1Clip | V2Clip | undefined;
  const request = { plan, assets, schemaVersion: plan.schemaVersion === 3 || plan.schemaVersion === 4 || plan.schemaVersion === 5 || plan.schemaVersion === 6 ? 2 : 1 } as RenderRequest;
  const source = clip ? clipAsset(clip, request) : undefined;
  const audio = request.schemaVersion === 1 ? request.assets.find((asset) => asset.id === "__audio_master")?.path : undefined;
  const music = isModern(plan) && plan.audio.musicAssetId && request.schemaVersion === 1
    ? request.assets.find((asset) => asset.id === plan.audio.musicAssetId)?.path
    : undefined;
  const captionItems = isModern(plan) && plan.captions.groups?.length
    ? plan.captions.groups
    : isModern(plan) ? plan.captions.words : plan.captions.items;
  const caption = captionItems
    .find((item) => frame >= item.output.startFrame && frame < item.output.endFrame);
  const captionGroup = caption && isCaptionGroup(caption) ? caption : undefined;
  const textHighlight = isModern(plan) ? activeEffect(plan, "textHighlight", frame) : undefined;
  const transition = isModern(plan) && !isV5(plan) ? activeEffect(plan, "visualTransition", frame) : undefined;
  const lightTheme = !isModern(plan) && plan.templateProps.theme === "light";
  const presentationColors = isV5(plan) ? paletteTokens(plan.presentation.palette) : undefined;
  const theme = presentationColors?.background ?? (lightTheme ? "#f5f1e8" : "#111318");
  const foreground = presentationColors?.text ?? (lightTheme ? "#141414" : "#ffffff");
  const v5CaptionStyle = isV5(plan)
    ? captionPresentation(plan.presentation.captions.layout, plan.presentation.captions.preset, presentationColors!)
    : undefined;
  const v5TransitionStyle = isV5(plan) && !isV6(plan) && clip
    ? transitionPresentation(
      plan.presentation.transition.kind,
      frame - clip.output.startFrame,
      plan.presentation.transition.durationFrames,
      presentationColors!,
    )
    : undefined;
  const v6Transition = isV6(plan)
    ? plan.styleExecution.transitions.find((item) => item.durationFrames > 0
      && frame >= item.boundaryFrame - item.durationFrames
      && frame < item.boundaryFrame)
    : undefined;
  const v6TransitionProgress = v6Transition
    ? (frame - (v6Transition.boundaryFrame - v6Transition.durationFrames)) / v6Transition.durationFrames
    : 0;
  const v6CaptionToken = isV6(plan)
    ? plan.styleExecution.captionTokens.find((item) => frame >= item.output.startFrame && frame < item.output.endFrame)
    : undefined;

  return (
    <AbsoluteFill style={{ backgroundColor: theme, color: foreground, fontFamily: "Arial, sans-serif" }}>
      {source && clip ? (
        <Sequence from={clip.output.startFrame} durationInFrames={clip.output.endFrame - clip.output.startFrame}>
          <OffthreadVideo
            src={source.path}
            muted
            startFrom={sourceTimestampToCompositionFrame(clipSource(clip).startMicroseconds, fps)}
            style={clipStyle(clip, width, height, frame, plan)}
          />
        </Sequence>
      ) : null}
      {transition?.output ? (
        <AbsoluteFill style={{
          backgroundColor: "#000000",
          opacity: transitionOpacity(frame, transition.output, transition.parameters.amount ?? 0.2),
        }} />
      ) : null}
      {v5TransitionStyle ? <AbsoluteFill style={v5TransitionStyle} /> : null}
      {v6Transition ? <AbsoluteFill style={{
        backgroundColor: v6Transition.kind === "dissolve" ? foreground : theme,
        opacity: v6Transition.kind === "cut"
          ? 0
          : v6Transition.kind === "fade"
            ? Math.sin(v6TransitionProgress * Math.PI)
            : Math.sin(v6TransitionProgress * Math.PI) * 0.65,
        clipPath: v6Transition.kind === "wipe"
          ? wipeClipPath(v6Transition.direction, v6TransitionProgress)
          : undefined,
      }} /> : null}
      {audio && !isModern(plan) ? plan.audio.sourceClips.map((audioClip) => {
        const videoClip = plan.video.clips.find((item) => item.segmentId === audioClip.segmentId);
        if (!videoClip) return null;
        return (
          <Sequence key={`${audioClip.segmentId}-${audioClip.output.startFrame}`} from={audioClip.output.startFrame} durationInFrames={audioClip.output.endFrame - audioClip.output.startFrame}>
            <Audio src={audio} startFrom={sourceStartFrame(videoClip.mapping, fps)} volume={audioClip.gain} />
          </Sequence>
        );
      }) : null}
      {isModern(plan) ? plan.video.clips.map((audioClip, index) => {
        const sourceAsset = request.schemaVersion === 2
          ? request.assets.find((item) => item.sourceAssetId === audioClip.sourceAssetId)
          : undefined;
        const audioSource = request.schemaVersion === 2
          ? sourceAsset?.audioPath
          : audio ?? request.assets.find((item) => item.id === audioClip.sourceAssetId)?.path;
        if (!audioSource) return null;
        const duration = audioClip.output.endFrame - audioClip.output.startFrame;
        return (
          <Sequence key={`v2-audio-${index}`} from={audioClip.output.startFrame} durationInFrames={duration}>
            <Audio
              src={audioSource}
              startFrom={sourceTimestampToCompositionFrame(audioClip.master.startMicroseconds, fps)}
              volume={(localFrame) => plan.audio.sourceGain * fadeVolume(
                localFrame,
                duration,
                plan.audio.fadeInFrames ?? 0,
                plan.audio.fadeOutFrames ?? 0,
              )}
            />
          </Sequence>
        );
      }) : null}
      {isModern(plan) && music ? (
        <Audio
          src={music}
          volume={(plan.audio.musicGain ?? 1) * (1 - (plan.audio.ducking ?? 0))}
        />
      ) : null}
      {!isModern(plan) && plan.templateProps.title ? <div style={{ position: "absolute", top: 100, left: 70, right: 70, fontSize: 58, fontWeight: 700 }}>{plan.templateProps.title}</div> : null}
      {caption && v5CaptionStyle !== null && (isModern(plan) || plan.templateProps.captions !== "none") ? (
        <Sequence from={caption.output.startFrame} durationInFrames={caption.output.endFrame - caption.output.startFrame}>
          <div style={{
            position: "absolute",
            bottom: captionGroup ? 220 : 180,
            left: 70,
            right: 70,
            padding: 24,
            textAlign: "center",
            fontSize: isModern(plan) || plan.templateProps.captions === "emphasis" ? 58 : 44,
            fontWeight: 700,
            backgroundColor: "rgba(0,0,0,0.72)",
            borderRadius: 18,
            overflow: "hidden",
            display: "-webkit-box",
            WebkitBoxOrient: "vertical",
            WebkitLineClamp: captionGroup?.maxLines ?? 2,
            opacity: captionGroup?.animation === "fade"
              ? captionOpacity(frame, caption.output)
              : 1,
            ...v5CaptionStyle,
            ...(v6CaptionToken ? {
              top: v6CaptionToken.bbox.y * height,
              bottom: undefined,
              left: v6CaptionToken.bbox.x * width,
              right: undefined,
              width: v6CaptionToken.bbox.width * width,
              minHeight: v6CaptionToken.bbox.height * height,
              fontSize: v6CaptionToken.relativeSize * height,
              textTransform: v6CaptionToken.casing === "upper"
                ? "uppercase"
                : v6CaptionToken.casing === "lower"
                  ? "lowercase"
                  : v6CaptionToken.casing === "title"
                    ? "capitalize"
                    : "none",
            } satisfies React.CSSProperties : {}),
          }}>
            {captionGroup
              ? captionGroup.words.map((word, index) => (
                <React.Fragment key={`${word.output.startFrame}-${index}`}>
                  {index > 0 ? " " : null}
                  <span style={{ color: textHighlight && captionGroup.highlight === "activeWord" && frame >= word.output.startFrame && frame < word.output.endFrame ? presentationColors?.accent ?? "#ffe45c" : foreground }}>
                    {word.text}
                  </span>
                </React.Fragment>
              ))
              : caption.text}
          </div>
        </Sequence>
      ) : null}
    </AbsoluteFill>
  );
};

function captionOpacity(frame: number, output: OutputRange): number {
  const fadeFrames = Math.min(3, Math.floor((output.endFrame - output.startFrame) / 2));
  if (fadeFrames === 0) return 1;
  return interpolate(
    frame,
    [output.startFrame, output.startFrame + fadeFrames, output.endFrame - fadeFrames, output.endFrame],
    [0, 1, 1, 0],
    { extrapolateLeft: "clamp", extrapolateRight: "clamp" },
  );
}

function transitionOpacity(frame: number, output: OutputRange, amount: number): number {
  const middle = (output.startFrame + output.endFrame) / 2;
  return interpolate(
    frame,
    [output.startFrame, middle, output.endFrame],
    [0, amount, 0],
    { extrapolateLeft: "clamp", extrapolateRight: "clamp" },
  );
}

function fadeVolume(frame: number, duration: number, fadeInFrames: number, fadeOutFrames: number): number {
  const fadeIn = Math.min(fadeInFrames, Math.floor(duration / 2));
  const fadeOut = Math.min(fadeOutFrames, Math.floor(duration / 2));
  const inVolume = fadeIn === 0 ? 1 : Math.min(1, frame / fadeIn);
  const outVolume = fadeOut === 0 ? 1 : Math.min(1, (duration - frame) / fadeOut);
  return Math.max(0, Math.min(inVolume, outVolume));
}
