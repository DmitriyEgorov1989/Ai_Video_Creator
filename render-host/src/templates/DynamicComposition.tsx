import React from "react";
import { AbsoluteFill, Audio, cancelRender, continueRender, delayRender, Freeze, interpolate, OffthreadVideo, Sequence, useCurrentFrame, useVideoConfig } from "remotion";
import { loadCaptionFonts } from "../fonts.js";
import type { Caption, EditPlan, EditPlanV2, EditPlanV3, EditPlanV4, EditPlanV5, EditPlanV6, EditPlanV7, OutputRange, RenderRequest, SourceMapping, SourceTimeRange } from "../contracts.js";
import { captionAppearancePresentation, captionPresentation, captionTokenPresentation, fontFamilyForPreset, motionAtFrame, paletteTokens, presentationZoomScale, transitionPresentation, transitionPresentationV6 } from "./presentation.js";

// Node imports the composition for CLI discovery too; only the browser loads fonts.
if (typeof document !== "undefined") {
  const handle = delayRender("Loading local caption fonts");
  loadCaptionFonts(document, FontFace)
    .then(() => continueRender(handle))
    .catch((error: unknown) => cancelRender(error));
}

type V1Clip = EditPlan["video"]["clips"][number];
type V2Clip = EditPlanV2["video"]["clips"][number];
type ModernPlan = EditPlanV2 | EditPlanV3 | EditPlanV4 | EditPlanV5 | EditPlanV6 | EditPlanV7;
type V2CaptionWord = EditPlanV2["captions"]["words"][number];
type V2CaptionGroup = NonNullable<EditPlanV2["captions"]["groups"]>[number];

function isModern(plan: EditPlan | ModernPlan): plan is ModernPlan {
  return plan.schemaVersion !== 1;
}

function isV5(plan: EditPlan | ModernPlan): plan is EditPlanV5 | EditPlanV6 | EditPlanV7 {
  return plan.schemaVersion === 5 || plan.schemaVersion === 6 || plan.schemaVersion === 7;
}

function isV6(plan: EditPlan | ModernPlan): plan is EditPlanV6 | EditPlanV7 {
  return plan.schemaVersion === 6 || plan.schemaVersion === 7;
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
  const styleShot = isV6(plan)
    ? plan.styleExecution.shots.find((item) => frame >= item.output.startFrame && frame < item.output.endFrame)
    : undefined;
  const styleMotion = motionAtFrame(styleShot?.motionKeyframes ?? [], frame);
  const zoomEffect = isModern(plan) && !isV6(plan) ? activeEffect(plan, "dynamicZoom", frame) : undefined;
  const effectProgress = zoomEffect?.output
    ? (frame - zoomEffect.output.startFrame) / Math.max(1, zoomEffect.output.endFrame - zoomEffect.output.startFrame - 1)
    : 0;
  const cropZoom = crop.zoom * (1 + (zoomEffect?.parameters.amount ?? 0) * effectProgress);
  const zoom = (isV5(plan) && !isV6(plan) ? presentationZoomScale(cropZoom, plan.presentation.zoom.amount) : cropZoom) * styleMotion.scale;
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
  const request = { plan, assets, schemaVersion: plan.schemaVersion >= 3 ? 2 : 1 } as RenderRequest;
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
  const captionAppearance = plan.schemaVersion === 7 ? plan.captionAppearance : undefined;
  const captionAnimation = captionAppearance?.recipe.animation ?? (captionGroup?.animation === "fade" ? "Fade" : "None");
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
  const v6TransitionStyle = v6Transition ? transitionPresentationV6(v6Transition, frame) : null;
  const incomingClip = v6Transition
    ? plan.video.clips.find((item) => item.output.startFrame === v6Transition.boundaryFrame)
    : undefined;
  const incomingSource = incomingClip ? clipAsset(incomingClip, request) : undefined;
  const v6CaptionToken = isV6(plan)
    ? plan.styleExecution.captionTokens.find((item) => frame >= item.output.startFrame && frame < item.output.endFrame)
    : undefined;
  const appearanceStyle = captionAppearance
    ? captionAppearancePresentation(captionAppearance, width, height, frame / plan.output.durationFrames) : undefined;

  return (
    <AbsoluteFill style={{
      backgroundColor: v6TransitionStyle?.backgroundColor ?? theme,
      color: foreground,
      fontFamily: isV6(plan) ? fontFamilyForPreset(plan.presentation.fontPreset) : "Arial, sans-serif",
    }}>
      {source && clip ? (
        <AbsoluteFill style={v6TransitionStyle?.outgoing}>
          <Sequence from={clip.output.startFrame} durationInFrames={clip.output.endFrame - clip.output.startFrame}>
            <OffthreadVideo
              src={source.path}
              muted
              startFrom={sourceTimestampToCompositionFrame(clipSource(clip).startMicroseconds, fps)}
              style={clipStyle(clip, width, height, frame, plan)}
            />
          </Sequence>
        </AbsoluteFill>
      ) : null}
      {v6Transition && v6TransitionStyle && incomingClip && incomingSource ? (
        <AbsoluteFill style={v6TransitionStyle.incoming}>
          <Sequence
            from={v6Transition.boundaryFrame - v6Transition.durationFrames}
            durationInFrames={v6Transition.durationFrames}
          >
            {/* projectionVersion 1 previews the first incoming frame; playback starts at the boundary. */}
            <Freeze frame={0}>
              <OffthreadVideo
                src={incomingSource.path}
                muted
                startFrom={sourceTimestampToCompositionFrame(clipSource(incomingClip).startMicroseconds, fps)}
                style={clipStyle(incomingClip, width, height, v6Transition.boundaryFrame, plan)}
              />
            </Freeze>
          </Sequence>
        </AbsoluteFill>
      ) : null}
      {transition?.output ? (
        <AbsoluteFill style={{
          backgroundColor: "#000000",
          opacity: transitionOpacity(frame, transition.output, transition.parameters.amount ?? 0.2),
        }} />
      ) : null}
      {v5TransitionStyle ? <AbsoluteFill style={v5TransitionStyle} /> : null}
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
            opacity: captionAnimation === "Fade"
              ? captionOpacity(frame, caption.output)
              : 1,
            ...v5CaptionStyle,
            ...(v6CaptionToken ? captionTokenPresentation(v6CaptionToken, width, height) : {}),
            ...appearanceStyle,
            ...(captionAppearance ? {display: "flex", alignItems: "center", justifyContent: "center", backgroundColor: "transparent"} : {}),
          }}>
            <div style={captionAppearance ? {
              display: "-webkit-box", WebkitBoxOrient: "vertical", WebkitLineClamp: captionAppearance.recipe.maximumLines,
              width: "fit-content", maxWidth: "100%", maxHeight: "100%", overflow: "hidden", boxSizing: "border-box",
              backgroundColor: appearanceStyle?.backgroundColor,
              padding: captionAppearance.recipe.backgroundOpacityFraction > 0 ? captionAppearance.recipe.fontSizeHeightFraction * height * 0.15 : 0,
            } : {display: "contents"}}>
            {captionGroup
              ? captionGroup.words.map((word, index) => (
                <React.Fragment key={`${word.output.startFrame}-${index}`}>
                  {index > 0 ? " " : null}
                  <span style={{
                    visibility: captionAnimation === "WordByWord" && frame < word.output.startFrame ? "hidden" : "visible",
                    color: captionAppearance
                      ? captionAppearance.highlight === "ActiveWord" && frame >= word.output.startFrame && frame < word.output.endFrame
                        ? captionAppearance.highlightRgb : captionAppearance.recipe.foregroundRgb
                      : textHighlight && captionGroup.highlight === "activeWord" && frame >= word.output.startFrame && frame < word.output.endFrame
                        ? presentationColors?.accent ?? "#ffe45c" : foreground,
                  }}>
                    {word.text}
                  </span>
                </React.Fragment>
              ))
              : caption.text}
            </div>
          </div>
        </Sequence>
      ) : null}
    </AbsoluteFill>
  );
};

function captionOpacity(frame: number, output: OutputRange): number {
  const fadeFrames = Math.min(3, Math.floor((output.endFrame - output.startFrame) / 2));
  if (fadeFrames === 0) return 1;
  // Two fades may meet at one peak; Remotion rejects duplicate interpolation points.
  if (output.startFrame + fadeFrames === output.endFrame - fadeFrames) {
    return interpolate(frame, [output.startFrame, output.startFrame + fadeFrames, output.endFrame], [0, 1, 0],
      { extrapolateLeft: "clamp", extrapolateRight: "clamp" });
  }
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
