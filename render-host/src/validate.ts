import { access } from "node:fs/promises";
import { isAbsolute, resolve } from "node:path";
import type { OutputRange, RenderRequest, SourceMapping } from "./contracts.js";

export interface ValidationIssue {
  code: string;
  path: string;
  message: string;
}
const knownCrops = new Set(["fit", "centerCrop"]);
const knownCaptionPresets = new Set(["none", "minimal", "emphasis"]);
const knownThemes = new Set(["light", "dark"]);

function issue(code: string, path: string, message: string): ValidationIssue {
  return { code, path, message };
}
function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function requiredString(value: unknown, path: string, issues: ValidationIssue[]): value is string {
  if (typeof value !== "string" || value.length === 0) {
    issues.push(issue("required_string", path, "A non-empty string is required."));
    return false;
  }
  return true;
}

function validRange(value: unknown, path: string, duration: number, issues: ValidationIssue[]): value is OutputRange {
  if (!isRecord(value) || !Number.isInteger(value.startFrame) || !Number.isInteger(value.endFrame)) {
    issues.push(issue("range_invalid", path, "A range must contain integer startFrame and endFrame."));
    return false;
  }
  const startFrame = value.startFrame as number;
  const endFrame = value.endFrame as number;
  if (startFrame < 0 || endFrame <= startFrame || endFrame > duration) {
    issues.push(issue("range_out_of_bounds", path, "The range must be inside the output timeline."));
    return false;
  }
  return true;
}

function validSourceRange(value: unknown, path: string, issues: ValidationIssue[]): boolean {
  if (!isRecord(value)
    || !Number.isInteger(value.startMicroseconds)
    || !Number.isInteger(value.endMicroseconds)
    || (value.startMicroseconds as number) < 0
    || (value.endMicroseconds as number) <= (value.startMicroseconds as number)) {
    issues.push(issue("mapping_invalid", path, "A source range must contain increasing non-negative microsecond boundaries."));
    return false;
  }
  return true;
}

function validMapping(value: unknown, path: string, issues: ValidationIssue[]): value is SourceMapping {
  if (!isRecord(value)) {
    issues.push(issue("mapping_invalid", path, "Source mapping must be an object."));
    return false;
  }

  const originalAssetValid = requiredString(value.originalAssetId, `${path}.originalAssetId`, issues);
  const masterAssetValid = requiredString(value.masterAssetId, `${path}.masterAssetId`, issues);
  const originalRangeValid = validSourceRange(value.original, `${path}.original`, issues);
  const masterRangeValid = validSourceRange(value.master, `${path}.master`, issues);
  if (!originalAssetValid || !masterAssetValid || !originalRangeValid || !masterRangeValid) {
    issues.push(issue("mapping_invalid", path, "Source mapping must identify valid Original and Master ranges."));
    return false;
  }
  return true;
}

function validatePlan(value: unknown, issues: ValidationIssue[]): boolean {
  if (!isRecord(value)) {
    issues.push(issue("plan_null", "plan", "Plan must be an object."));
    return false;
  }

  if ([2, 3, 4, 5, 6, 7].includes(Number(value.schemaVersion))) {
    validatePlanV2(value, issues);
    return issues.length === 0;
  }
  if (value.schemaVersion !== 1) issues.push(issue("schema_version", "plan.schemaVersion", "Only schema versions 1 through 7 are supported."));
  for (const name of ["jobId", "variantId", "revisionId", "analysisRevisionId"]) requiredString(value[name], `plan.${name}`, issues);
  if (!Number.isInteger(value.seed)) issues.push(issue("seed_invalid", "plan.seed", "Seed must be an integer."));
  if (value.template !== "dynamic") issues.push(issue("template_unknown", "plan.template", "Only the dynamic template is supported."));

  const output = value.output;
  let duration = 0;
  if (!isRecord(output)) {
    issues.push(issue("output_null", "plan.output", "Output profile is required."));
  } else {
    for (const name of ["width", "height", "durationFrames"]) {
      if (!Number.isInteger(output[name]) || (output[name] as number) <= 0) issues.push(issue("output_invalid", `plan.output.${name}`, "Must be a positive integer."));
    }
    duration = typeof output.durationFrames === "number" ? output.durationFrames : 0;
    const frameRate = output.frameRate;
    const numerator = isRecord(frameRate) ? frameRate.numerator : undefined;
    const denominator = isRecord(frameRate) ? frameRate.denominator : undefined;
    if (!Number.isInteger(numerator) || !Number.isInteger(denominator) || (numerator as number) <= 0 || (denominator as number) <= 0) {
      issues.push(issue("frame_rate_invalid", "plan.output.frameRate", "A positive rational frame rate is required."));
    }
  }

  const props = value.templateProps;
  if (!isRecord(props)) {
    issues.push(issue("template_props_null", "plan.templateProps", "Template properties are required."));
  } else {
    if (typeof props.captions !== "string" || !knownCaptionPresets.has(props.captions)) issues.push(issue("enum_unknown", "plan.templateProps.captions", "Unknown caption preset."));
    if (typeof props.theme !== "string" || !knownThemes.has(props.theme)) issues.push(issue("enum_unknown", "plan.templateProps.theme", "Unknown color theme."));
    if (props.title !== undefined && props.title !== null && typeof props.title !== "string") issues.push(issue("title_invalid", "plan.templateProps.title", "Title must be a string or null."));
  }

  const video = value.video;
  const segmentIds = new Set<string>();
  if (!isRecord(video) || !Array.isArray(video.clips) || video.clips.length === 0) {
    issues.push(issue("video_empty", "plan.video.clips", "At least one video clip is required."));
  } else {
    video.clips.forEach((clip, index) => {
      const path = `plan.video.clips[${index}]`;
      if (!isRecord(clip)) {
        issues.push(issue("clip_invalid", path, "Video clip must be an object."));
        return;
      }
      if (requiredString(clip.segmentId, `${path}.segmentId`, issues)) segmentIds.add(clip.segmentId);
      validMapping(clip.mapping, `${path}.mapping`, issues);
      if (!knownCrops.has(String(clip.crop))) issues.push(issue("enum_unknown", `${path}.crop`, "Unknown crop preset."));
      validRange(clip.output, `${path}.output`, duration, issues);
    });
  }

  const audio = value.audio;
  if (!isRecord(audio) || !Array.isArray(audio.sourceClips) || !Array.isArray(audio.musicClips)) {
    issues.push(issue("audio_invalid", "plan.audio", "Audio tracks must be initialized arrays."));
  } else {
    if (audio.musicClips.length !== 0) issues.push(issue("music_unsupported", "plan.audio.musicClips", "Music is not supported by the MVP."));
    audio.sourceClips.forEach((clip, index) => {
      if (!isRecord(clip)) {
        issues.push(issue("audio_clip_invalid", `plan.audio.sourceClips[${index}]`, "Audio clip must be an object."));
        return;
      }
      requiredString(clip.segmentId, `plan.audio.sourceClips[${index}].segmentId`, issues);
      validRange(clip.output, `plan.audio.sourceClips[${index}].output`, duration, issues);
      if (typeof clip.gain !== "number" || clip.gain < 0) issues.push(issue("gain_invalid", `plan.audio.sourceClips[${index}].gain`, "Gain must be a non-negative number."));
    });
  }

  const captions = value.captions;
  if (!isRecord(captions) || !Array.isArray(captions.items)) {
    issues.push(issue("captions_invalid", "plan.captions.items", "Caption items must be an initialized array."));
  } else {
    captions.items.forEach((caption, index) => {
      if (!isRecord(caption) || !requiredString(caption.text, `plan.captions.items[${index}].text`, issues)) return;
      validRange(caption.output, `plan.captions.items[${index}].output`, duration, issues);
    });
  }

  const overlays = value.overlays;
  if (!isRecord(overlays) || !Array.isArray(overlays.items)) issues.push(issue("overlays_invalid", "plan.overlays.items", "Overlay items must be an initialized array."));
  return issues.length === 0;
}

function validCaptionAppearance(value: unknown): boolean {
  if (!isRecord(value) || !isRecord(value.recipe)) return false;
  const r = value.recipe;
  const keys = ["recipe", "fontPreset", "highlight", "highlightRgb", "borderWidthHeightFraction", "confidenceFraction", "fontIsApproximate"];
  const recipeKeys = ["leftFraction", "topFraction", "widthFraction", "heightFraction", "fontSizeHeightFraction", "weight",
    "foregroundRgb", "backgroundRgb", "backgroundOpacityFraction", "border", "casing", "animation", "maximumLines"];
  if (Object.keys(value).some(k => ![...keys, "italic", "placements", "ownerApproval"].includes(k)) || keys.some(k => !(k in value))
    || Object.keys(r).length !== recipeKeys.length || recipeKeys.some(k => !(k in r))) return false;
  const number = (v: unknown, min: number, max: number): v is number => typeof v === "number" && Number.isFinite(v) && v >= min && v <= max;
  const color = (v: unknown) => typeof v === "string" && /^#[0-9A-F]{6}$/.test(v);
  const oneOf = (v: unknown, values: readonly string[]) => typeof v === "string" && values.includes(v);
  if ("italic" in value && typeof value.italic !== "boolean") return false;
  if ("ownerApproval" in value) {
    const approval = value.ownerApproval;
    if (!isRecord(approval) || Object.keys(approval).length !== 2
      || typeof approval.previewSha256 !== "string" || !/^[0-9a-f]{64}$/.test(approval.previewSha256)
      || typeof approval.approvedAt !== "string" || !/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|\+00:00)$/.test(approval.approvedAt)
      || !Number.isFinite(Date.parse(approval.approvedAt)) || Date.parse(approval.approvedAt) <= Date.parse("0001-01-01T00:00:00Z")) return false;
  }
  if ("placements" in value) {
    if (!Array.isArray(value.placements) || value.placements.length > 2) return false;
    let end = 0;
    for (const p of value.placements) {
      const placementKeys = ["startFraction", "endFraction", "leftFraction", "topFraction", "widthFraction", "heightFraction"];
      if (!isRecord(p) || Object.keys(p).length !== 6 || placementKeys.some(k => !(k in p))
        || p.startFraction !== end || !number(p.endFraction, 0, 1) || p.endFraction <= end
        || !number(p.leftFraction, 0, 1) || !number(p.topFraction, 0, 1)
        || !number(p.widthFraction, Number.MIN_VALUE, 1) || !number(p.heightFraction, Number.MIN_VALUE, 1)
        || p.leftFraction + p.widthFraction > 1 || p.topFraction + p.heightFraction > 1) return false;
      end = p.endFraction;
    }
    if (value.placements.length > 0 && end !== 1) return false;
  }
  return number(r.leftFraction, 0, 1) && number(r.topFraction, 0, 1)
    && number(r.widthFraction, Number.MIN_VALUE, 1) && number(r.heightFraction, Number.MIN_VALUE, 1)
    && r.leftFraction + r.widthFraction <= 1 && r.topFraction + r.heightFraction <= 1
    && number(r.fontSizeHeightFraction, Number.MIN_VALUE, 0.2) && number(r.backgroundOpacityFraction, 0, 1)
    && oneOf(r.weight, ["Regular", "Medium", "Bold"]) && color(r.foregroundRgb) && color(r.backgroundRgb)
    && oneOf(r.border, ["None", "Outline", "Shadow"]) && oneOf(r.casing, ["AsSpoken", "Uppercase"])
    && oneOf(r.animation, ["None", "Fade", "WordByWord"]) && [1, 2].includes(Number(r.maximumLines)) && typeof r.maximumLines === "number"
    && oneOf(value.fontPreset, ["Inter", "Montserrat", "RobotoCondensed", "PTSerif"])
    && oneOf(value.highlight, ["None", "ActiveWord"]) && color(value.highlightRgb)
    && number(value.borderWidthHeightFraction, 0, 0.02) && number(value.confidenceFraction, 0, 1)
    && typeof value.fontIsApproximate === "boolean";
}

function validatePlanV2(value: Record<string, unknown>, issues: ValidationIssue[]): void {
  for (const name of ["jobId", "variantId", "revisionId", "analysisRevisionId"]) requiredString(value[name], `plan.${name}`, issues);
  const output = value.output;
  let duration = 0;
  if (!isRecord(output)) {
    issues.push(issue("output_null", "plan.output", "Output profile is required."));
  } else {
    for (const name of ["width", "height", "durationFrames"]) {
      if (!Number.isInteger(output[name]) || (output[name] as number) <= 0) issues.push(issue("output_invalid", `plan.output.${name}`, "Must be a positive integer."));
    }
    duration = typeof output.durationFrames === "number" ? output.durationFrames : 0;
  }
  const sourceDurations = new Map<string, number>();
  if ([3, 4, 5, 6, 7].includes(Number(value.schemaVersion))) {
    const sources = value.sources;
    if (!Array.isArray(sources) || sources.length === 0) {
      issues.push(issue("source_invalid", "plan.sources", "At least one source identity is required."));
    } else {
      const originalIds = new Set<string>();
      sources.forEach((source, index) => {
        const path = `plan.sources[${index}]`;
        if (!isRecord(source)
          || !requiredString(source.originalAssetId, `${path}.originalAssetId`, issues)
          || !requiredString(source.masterAssetId, `${path}.masterAssetId`, issues)
          || !Number.isInteger(source.durationMicroseconds)
          || Number(source.durationMicroseconds) <= 0) {
          issues.push(issue("source_invalid", path, "Source identity and positive duration are required."));
          return;
        }
        if (originalIds.has(source.originalAssetId) || sourceDurations.has(source.masterAssetId)) {
          issues.push(issue("source_duplicate", path, "Original and Master source IDs must be unique."));
        }
        originalIds.add(source.originalAssetId);
        sourceDurations.set(source.masterAssetId, Number(source.durationMicroseconds));
      });
    }
  } else {
    const source = value.source;
    if (!isRecord(source)) issues.push(issue("source_invalid", "plan.source", "Source identity is required."));
    else {
      requiredString(source.originalAssetId, "plan.source.originalAssetId", issues);
      requiredString(source.masterAssetId, "plan.source.masterAssetId", issues);
    }
  }
  const video = value.video;
  if (!isRecord(video) || !Array.isArray(video.clips) || video.clips.length === 0) {
    issues.push(issue("video_empty", "plan.video.clips", "At least one video clip is required."));
  } else {
    let expectedStart = 0;
    video.clips.forEach((clip, index) => {
      const path = `plan.video.clips[${index}]`;
      if (!isRecord(clip)) { issues.push(issue("clip_invalid", path, "Video clip must be an object.")); return; }
      const sourceAssetValid = requiredString(clip.sourceAssetId, `${path}.sourceAssetId`, issues);
      validSourceRange(clip.source, `${path}.source`, issues);
      const masterRangeValid = validSourceRange(clip.master, `${path}.master`, issues);
      if ([3, 4, 5, 6, 7].includes(Number(value.schemaVersion)) && sourceAssetValid) {
        const sourceDuration = sourceDurations.get(clip.sourceAssetId as string);
        if (sourceDuration === undefined) {
          issues.push(issue("source_unknown", `${path}.sourceAssetId`, "Clip must reference a declared Master source."));
        } else if (masterRangeValid && isRecord(clip.master) && Number(clip.master.endMicroseconds) > sourceDuration) {
          issues.push(issue("mapping_out_of_bounds", `${path}.master`, "Clip Master range exceeds its source duration."));
        }
      }
      if (!isRecord(clip.crop) || !["fit", "fill"].includes(String(clip.crop.preset))) issues.push(issue("enum_unknown", `${path}.crop.preset`, "Unknown crop preset."));
      else {
        const crop = clip.crop;
        if (![crop.focalX, crop.focalY].every((coordinate) => typeof coordinate === "number" && coordinate >= 0 && coordinate <= 1)
          || typeof crop.zoom !== "number" || crop.zoom < 1 || crop.zoom > 4) {
          issues.push(issue("crop_invalid", `${path}.crop`, "Crop coordinates and zoom are outside supported bounds."));
        }
        if (crop.fallback !== undefined && !["fit", "center"].includes(String(crop.fallback))) issues.push(issue("enum_unknown", `${path}.crop.fallback`, "Unknown crop fallback."));
        if (crop.keyframes !== undefined) {
          if (!Array.isArray(crop.keyframes)) {
            issues.push(issue("crop_keyframes_invalid", `${path}.crop.keyframes`, "Crop keyframes must be an array."));
          } else {
            let previous: Record<string, unknown> | undefined;
            crop.keyframes.forEach((keyframe, keyframeIndex) => {
              const keyframePath = `${path}.crop.keyframes[${keyframeIndex}]`;
              if (!isRecord(keyframe)
                || !Number.isInteger(keyframe.outputFrame)
                || Number(keyframe.outputFrame) < 0
                || Number(keyframe.outputFrame) >= duration
                || ![keyframe.focalX, keyframe.focalY].every((coordinate) => typeof coordinate === "number" && coordinate >= 0 && coordinate <= 1)
                || typeof keyframe.zoom !== "number" || keyframe.zoom < 1 || keyframe.zoom > 4) {
                issues.push(issue("crop_keyframes_invalid", keyframePath, "Crop keyframe values are outside supported bounds."));
                return;
              }
              if (previous) {
                if (Number(keyframe.outputFrame) <= Number(previous.outputFrame)) issues.push(issue("crop_keyframes_invalid", keyframePath, "Crop keyframes must be ordered by output frame."));
                if (Math.abs(Number(keyframe.focalX) - Number(previous.focalX)) > 0.150001
                  || Math.abs(Number(keyframe.focalY) - Number(previous.focalY)) > 0.150001) {
                  issues.push(issue("crop_jump", keyframePath, "Crop movement between keyframes exceeds the safe bound."));
                }
              }
              previous = keyframe;
            });
          }
        }
      }
      if (!Array.isArray(clip.effects)) issues.push(issue("effects_invalid", `${path}.effects`, "Clip effects must be an array."));
      const range = clip.output;
      if (validRange(range, `${path}.output`, duration, issues)) {
        if (range.startFrame !== expectedStart) issues.push(issue("video.timeline_not_contiguous", `${path}.output`, "Video clips must be contiguous."));
        expectedStart = range.endFrame;
      }
    });
    if (expectedStart !== duration) issues.push(issue("video.duration_mismatch", "plan.video.clips", "Video clips must end at output duration."));
  }
  const effects = value.effects;
  if (!Array.isArray(effects)) issues.push(issue("effects_invalid", "plan.effects", "Effects must be an array."));
  else {
    const enrichedTypes = new Set(["dynamicZoom", "textHighlight", "visualTransition"]);
    const appliedSkills = new Set<string>();
    if (Array.isArray(value.skills)) {
      value.skills.forEach((skill) => {
        if (isRecord(skill) && skill.status === "applied" && typeof skill.id === "string") appliedSkills.add(skill.id);
      });
    }
    const ids = new Set<string>();
    const transitions: Array<{ startFrame: number; endFrame: number }> = [];
    effects.forEach((effect, index) => {
      const path = `plan.effects[${index}]`;
      if (!isRecord(effect) || !["speed", "transition", "blur", ...enrichedTypes].includes(String(effect.type)) || !isRecord(effect.parameters)) {
        issues.push(issue("effect_unsupported", path, "Effect type and closed parameters are required."));
        return;
      }
      if (["code", "path", "script"].some((key) => key in effect)) issues.push(issue("effect_code_forbidden", path, "Effects cannot contain executable code or paths."));
      if (!enrichedTypes.has(String(effect.type))) return;
      if (!requiredString(effect.id, `${path}.id`, issues) || ids.has(String(effect.id))) {
        issues.push(issue("effect_identity", `${path}.id`, "Enriched effect IDs must be present and unique."));
      } else {
        ids.add(String(effect.id));
      }
      if (!requiredString(effect.sourceSkillId, `${path}.sourceSkillId`, issues) || !appliedSkills.has(String(effect.sourceSkillId))) {
        issues.push(issue("effect_provenance", `${path}.sourceSkillId`, "Effect must reference an applied skill."));
      }
      if (validRange(effect.output, `${path}.output`, duration, issues) && effect.type === "visualTransition" && isRecord(effect.output)) {
        transitions.push({ startFrame: Number(effect.output.startFrame), endFrame: Number(effect.output.endFrame) });
      }
    });
    transitions.sort((left, right) => left.startFrame - right.startFrame);
    for (let index = 1; index < transitions.length; index++) {
      if (transitions[index].startFrame < transitions[index - 1].endFrame) {
        issues.push(issue("effect_conflict", "plan.effects", "Visual transitions cannot overlap."));
      }
    }
  }
  const captions = value.captions;
  if (!isRecord(captions) || !Array.isArray(captions.words)) issues.push(issue("captions_invalid", "plan.captions.words", "Caption words must be an array."));
  else captions.words.forEach((word, index) => { if (!isRecord(word) || !requiredString(word.text, `plan.captions.words[${index}].text`, issues)) return; validRange(word.output, `plan.captions.words[${index}].output`, duration, issues); });
  if (isRecord(captions) && captions.groups !== undefined) {
    if (!Array.isArray(captions.groups)) {
      issues.push(issue("caption_group_invalid", "plan.captions.groups", "Caption groups must be an array."));
    } else {
      captions.groups.forEach((group, index) => {
        const path = `plan.captions.groups[${index}]`;
        if (!isRecord(group)
          || !requiredString(group.text, `${path}.text`, issues)
          || !Array.isArray(group.words)
          || group.words.length === 0
          || ![1, 2].includes(Number(group.maxLines))
          || !["none", "activeWord"].includes(String(group.highlight))
          || !["none", "fade"].includes(String(group.animation))
          || group.placement !== "bottomSafe") {
          issues.push(issue("caption_group_invalid", path, "Caption group must use bounded lines, highlight, animation and safe placement."));
          return;
        }
        validRange(group.output, `${path}.output`, duration, issues);
        group.words.forEach((word, wordIndex) => {
          if (!isRecord(word) || !requiredString(word.text, `${path}.words[${wordIndex}].text`, issues)) return;
          validRange(word.output, `${path}.words[${wordIndex}].output`, duration, issues);
        });
      });
    }
  }
  if (!isRecord(value.audio) || typeof value.audio.sourceGain !== "number" || value.audio.sourceGain < 0 || value.audio.sourceGain > 4) {
    issues.push(issue("audio_invalid", "plan.audio.sourceGain", "Source gain must be between 0 and 4."));
  } else {
    const audio = value.audio;
    if (audio.ducking !== undefined
      && (typeof audio.ducking !== "number" || audio.ducking < 0 || audio.ducking > 1 || typeof audio.musicAssetId !== "string" || audio.musicAssetId.length === 0)) {
      issues.push(issue("audio_ducking_invalid", "plan.audio.ducking", "Ducking requires a known music asset ID and a value from 0 to 1."));
    }
    if ([audio.fadeInFrames, audio.fadeOutFrames].some((frames) => frames !== undefined && (!Number.isInteger(frames) || Number(frames) < 0))) {
      issues.push(issue("audio_invalid", "plan.audio", "Audio fades must be non-negative frame counts."));
    }
    if ([audio.targetLoudnessLufs, audio.truePeakDbtp].some((level) => level !== undefined && (typeof level !== "number" || level > 0))) {
      issues.push(issue("audio_invalid", "plan.audio", "Loudness and true peak targets must not be positive."));
    }
  }
  if (!Array.isArray(value.skills)) issues.push(issue("skills_invalid", "plan.skills", "Applied skills must be an array."));
  else if ([4, 5, 6, 7].includes(Number(value.schemaVersion))) validateV4Skills(value.skills, issues);
  if (value.profile !== undefined && value.profile !== "instagram-reels") issues.push(issue("enum_unknown", "plan.profile", "Unknown output profile."));
  if (value.style !== undefined && (!isRecord(value.style)
    || !["auto", "expert-clean", "dynamic-viral", "cinematic", "premium-ads"].includes(String(value.style.requested))
    || !["expert-clean", "dynamic-viral", "cinematic", "premium-ads"].includes(String(value.style.resolved)))) {
    issues.push(issue("enum_unknown", "plan.style", "Unknown requested or resolved style."));
  }
  if (value.schemaVersion === 5 || value.schemaVersion === 6 || value.schemaVersion === 7) validateV5Presentation(value, issues);
  if (value.schemaVersion === 6 || value.schemaVersion === 7) validateV6StyleExecution(value, duration, issues);
  if (value.schemaVersion === 7 && !validCaptionAppearance(value.captionAppearance))
    issues.push(issue("caption_appearance.invalid", "plan.captionAppearance", "V7 requires bounded caption appearance."));
}

function validateV6StyleExecution(value: Record<string, unknown>, duration: number, issues: ValidationIssue[]): void {
  const execution = value.styleExecution;
  if (!closedObject(execution, "plan.styleExecution", ["projectionVersion", "recipeIdentity", "hardCutFrames", "shots", "transitions", "captionTokens", "fallbackReasons"], issues)) return;
  if (execution.projectionVersion !== 1) issues.push(issue("style_execution_projection_version_invalid", "plan.styleExecution.projectionVersion", "Projection version 1 is required."));
  if (typeof execution.recipeIdentity !== "string" || !/^[0-9a-f]{64}$/.test(execution.recipeIdentity)) {
    issues.push(issue("style_execution_recipe_identity_invalid", "plan.styleExecution.recipeIdentity", "Recipe identity must be a lowercase SHA-256."));
  }
  const hardCutFrames: number[] = [];
  if (!Array.isArray(execution.hardCutFrames)) {
    issues.push(issue("style_execution_hard_cuts_invalid", "plan.styleExecution.hardCutFrames", "Hard cuts must be an array of increasing interior frames."));
  } else {
    let previous = 0;
    execution.hardCutFrames.forEach((frame, index) => {
      if (!Number.isInteger(frame) || Number(frame) <= previous || Number(frame) >= duration) {
        issues.push(issue("style_execution_hard_cuts_invalid", `plan.styleExecution.hardCutFrames[${index}]`, "Hard cuts must be strictly increasing interior output frames."));
      } else {
        hardCutFrames.push(Number(frame));
      }
      previous = Number(frame);
    });
  }

  if (!Array.isArray(execution.shots) || execution.shots.length === 0) {
    issues.push(issue("style_execution_shots_invalid", "plan.styleExecution.shots", "At least one style shot is required."));
    return;
  }
  let expectedStart = 0;
  const shotBoundaries: number[] = [];
  execution.shots.forEach((shot, index) => {
    const path = `plan.styleExecution.shots[${index}]`;
    if (!closedObject(shot, path, ["output", "motionPreset", "motionKeyframes"], issues)) return;
    if (!validRange(shot.output, `${path}.output`, duration, issues)) return;
    const output = shot.output;
    if (output.startFrame !== expectedStart) issues.push(issue("style_execution_shots_not_contiguous", `${path}.output`, "Style shots must be contiguous."));
    expectedStart = output.endFrame;
    if (output.endFrame < duration) shotBoundaries.push(output.endFrame);
    if (!["static", "subtle-pan", "subtle-zoom", "subtle-zoom-pan"].includes(String(shot.motionPreset))) {
      issues.push(issue("style_execution_motion_preset_invalid", `${path}.motionPreset`, "Unknown motion preset."));
    }
    if (!Array.isArray(shot.motionKeyframes) || shot.motionKeyframes.length === 0) {
      issues.push(issue("style_execution_motion_keyframes_invalid", `${path}.motionKeyframes`, "At least one motion keyframe is required."));
    } else {
      let previousFrame = output.startFrame - 1;
      shot.motionKeyframes.forEach((keyframe, keyframeIndex) => {
        const keyframePath = `${path}.motionKeyframes[${keyframeIndex}]`;
        if (!closedObject(keyframe, keyframePath, ["outputFrame", "scale", "panX", "panY", "easing"], issues)) return;
        if (!Number.isInteger(keyframe.outputFrame)
          || Number(keyframe.outputFrame) < output.startFrame
          || Number(keyframe.outputFrame) >= output.endFrame
          || Number(keyframe.outputFrame) <= previousFrame
          || typeof keyframe.scale !== "number" || keyframe.scale < 1 || keyframe.scale > 1.25
          || typeof keyframe.panX !== "number" || Math.abs(keyframe.panX) > 1
          || typeof keyframe.panY !== "number" || Math.abs(keyframe.panY) > 1
          || !["linear", "ease-in-out"].includes(String(keyframe.easing))) {
          issues.push(issue("style_execution_motion_keyframes_invalid", keyframePath, "Motion keyframe values are outside the closed preset bounds."));
        }
        previousFrame = Number(keyframe.outputFrame);
      });
    }
  });
  if (expectedStart !== duration) issues.push(issue("style_execution_duration_mismatch", "plan.styleExecution.shots", "Style shots must cover the output duration."));
  if (hardCutFrames.length !== shotBoundaries.length || hardCutFrames.some((frame, index) => frame !== shotBoundaries[index])) {
    issues.push(issue("style_execution_boundaries_mismatch", "plan.styleExecution", "Hard cuts must match the interior style shot boundaries."));
  }
  if (!Array.isArray(execution.transitions) || execution.transitions.length !== hardCutFrames.length) {
    issues.push(issue("style_execution_transitions_invalid", "plan.styleExecution.transitions", "Exactly one transition is required per interior boundary."));
  } else {
    execution.transitions.forEach((transition, index) => {
      const path = `plan.styleExecution.transitions[${index}]`;
      if (!closedObject(transition, path, ["boundaryFrame", "kind", "durationFrames", "direction"], issues)) return;
      const previousBoundary = index === 0 ? 0 : hardCutFrames[index - 1];
      const nextBoundary = index + 1 < hardCutFrames.length ? hardCutFrames[index + 1] : duration;
      const maximumDuration = Math.min(Number(transition.boundaryFrame) - previousBoundary, nextBoundary - Number(transition.boundaryFrame));
      if (transition.boundaryFrame !== hardCutFrames[index]
        || !["cut", "dissolve", "fade", "wipe"].includes(String(transition.kind))
        || !Number.isInteger(transition.durationFrames) || Number(transition.durationFrames) < 0
        || transition.kind === "cut" && transition.durationFrames !== 0
        || transition.kind !== "cut" && transition.durationFrames === 0
        || Number(transition.durationFrames) > maximumDuration
        || !["none", "left", "right", "up", "down"].includes(String(transition.direction))
        || transition.kind === "wipe" && transition.direction === "none"
        || transition.kind !== "wipe" && transition.direction !== "none") {
        issues.push(issue("style_execution_transitions_invalid", path, "Transition must match its boundary and closed preset values."));
      }
    });
  }
  if (!Array.isArray(execution.captionTokens)) {
    issues.push(issue("style_execution_caption_tokens_invalid", "plan.styleExecution.captionTokens", "Caption tokens must be an array."));
  } else {
    execution.captionTokens.forEach((token, index) => {
      const path = `plan.styleExecution.captionTokens[${index}]`;
      if (!closedObject(token, path, ["output", "bbox", "relativeSize", "band", "casing"], issues)) return;
      const validOutput = closedObject(token.output, `${path}.output`, ["startFrame", "endFrame"], issues)
        && validRange(token.output, `${path}.output`, duration, issues);
      const bbox = token.bbox;
      const bboxValid = closedObject(bbox, `${path}.bbox`, ["x", "y", "width", "height"], issues)
        && [bbox.x, bbox.y].every((value) => typeof value === "number" && value >= 0 && value <= 1)
        && [bbox.width, bbox.height].every((value) => typeof value === "number" && value > 0 && value <= 1);
      const centerY = bboxValid ? Number(bbox.y) + Number(bbox.height) / 2 : -1;
      const bandValid = token.band === "upper"
        ? centerY < 1 / 3
        : token.band === "middle"
          ? centerY >= 1 / 3 && centerY < 2 / 3
          : token.band === "lower" && centerY >= 2 / 3;
      if (!validOutput || !bboxValid
        || typeof token.relativeSize !== "number" || token.relativeSize <= 0 || token.relativeSize > 1
        || !bandValid
        || !["as-spoken", "upper", "lower", "title"].includes(String(token.casing))) {
        issues.push(issue("style_execution_caption_tokens_invalid", path, "Caption token measurements must use closed normalized values."));
      }
    });
  }
  if (!Array.isArray(execution.fallbackReasons)) {
    issues.push(issue("style_execution_fallback_reasons_invalid", "plan.styleExecution.fallbackReasons", "Fallback reasons must be an array."));
  } else {
    execution.fallbackReasons.forEach((reason, index) => {
      const path = `plan.styleExecution.fallbackReasons[${index}]`;
      if (!closedObject(reason, path, ["code", "message"], issues)) return;
      requiredString(reason.code, `${path}.code`, issues);
      requiredString(reason.message, `${path}.message`, issues);
    });
  }
}

export function validateRenderExecution(request: RenderRequest): ValidationIssue[] {
  const issues = unsupportedMusic(request);
  if (request.plan.schemaVersion !== 6 && request.plan.schemaVersion !== 7) return issues;
  if ("overlays" in request.plan) {
    issues.push(issue(
      "operation_unsupported",
      "plan.overlays",
      "V6 does not execute overlay operations.",
    ));
  }
  request.plan.effects.forEach((effect, index) => {
    if (effect.type === "speed" || effect.type === "blur") {
      issues.push(issue(
        "operation_unsupported",
        `plan.effects[${index}]`,
        `V6 does not execute the '${effect.type}' operation.`,
      ));
    }
  });
  request.plan.styleExecution.transitions.forEach((transition, index) => {
    if (transition.kind === "cut") return;
    const hasOutgoing = request.plan.video.clips.some((clip) => clip.output.endFrame === transition.boundaryFrame);
    const hasIncoming = request.plan.video.clips.some((clip) => clip.output.startFrame === transition.boundaryFrame);
    if (!hasOutgoing || !hasIncoming) {
      issues.push(issue(
        "transition_boundary_unsupported",
        `plan.styleExecution.transitions[${index}].boundaryFrame`,
        "A soft V6 transition must join outgoing and incoming clips.",
      ));
    }
  });
  return issues;
}

function unsupportedMusic(value: unknown): ValidationIssue[] {
  if (!isRecord(value) || value.schemaVersion !== 2 || !isRecord(value.plan) || !isRecord(value.plan.audio)) return [];
  const audio = value.plan.audio;
  return audio.musicAssetId != null || audio.musicGain != null || audio.ducking != null
    ? [issue("music_unsupported", "plan.audio.musicAssetId", "Render Request V2 does not execute music operations.")]
    : [];
}

function closedObject(
  value: unknown,
  path: string,
  allowed: readonly string[],
  issues: ValidationIssue[],
): value is Record<string, unknown> {
  if (!isRecord(value)) {
    issues.push(issue("object_required", path, "A closed object is required."));
    return false;
  }
  Object.keys(value).forEach((key) => {
    if (!allowed.includes(key)) issues.push(issue("property_unknown", `${path}.${key}`, "Unknown properties are not allowed."));
  });
  return true;
}

function validateV5Presentation(value: Record<string, unknown>, issues: ValidationIssue[]): void {
  const guidN = /^(?!0{32}$)[0-9a-f]{32}$/;
  const sha256 = /^[0-9a-f]{64}$/;
  const analyzer = /^[A-Za-z0-9][A-Za-z0-9._+\-]{0,127}$/;
  const styleProfile = value.styleProfile;
  if (closedObject(styleProfile, "plan.styleProfile", ["id", "revisionId", "fingerprint", "provenance"], issues)) {
    if (typeof styleProfile.id !== "string" || !guidN.test(styleProfile.id)) issues.push(issue("style_profile_identity_invalid", "plan.styleProfile.id", "Style profile ID must be a nonzero lowercase GUID-N."));
    if (typeof styleProfile.revisionId !== "string" || !guidN.test(styleProfile.revisionId)) issues.push(issue("style_profile_identity_invalid", "plan.styleProfile.revisionId", "Style profile revision ID must be a nonzero lowercase GUID-N."));
    if (typeof styleProfile.fingerprint !== "string" || !sha256.test(styleProfile.fingerprint)) issues.push(issue("style_profile_fingerprint_invalid", "plan.styleProfile.fingerprint", "Style profile fingerprint must be a lowercase SHA-256."));
    if (!Array.isArray(styleProfile.provenance) || styleProfile.provenance.length === 0) {
      issues.push(issue("style_profile_provenance_invalid", "plan.styleProfile.provenance", "At least one provenance entry is required."));
    } else {
      styleProfile.provenance.forEach((entry, index) => {
        const path = `plan.styleProfile.provenance[${index}]`;
        if (!closedObject(entry, path, ["analyzerId", "analyzerVersion", "referenceSha256"], issues)) return;
        if (typeof entry.analyzerId !== "string" || !analyzer.test(entry.analyzerId)) issues.push(issue("style_profile_provenance_invalid", `${path}.analyzerId`, "Analyzer ID is invalid."));
        if (typeof entry.analyzerVersion !== "string" || !analyzer.test(entry.analyzerVersion)) issues.push(issue("style_profile_provenance_invalid", `${path}.analyzerVersion`, "Analyzer version is invalid."));
        if (typeof entry.referenceSha256 !== "string" || !sha256.test(entry.referenceSha256)) issues.push(issue("style_profile_provenance_invalid", `${path}.referenceSha256`, "Reference SHA-256 is invalid."));
      });
    }
  }

  const presentation = value.presentation;
  const isV6 = value.schemaVersion === 6 || value.schemaVersion === 7;
  const allowedProperties = isV6
    ? ["palette", "captions", "transition", "zoom", "fontPreset"]
    : ["palette", "captions", "transition", "zoom"];
  if (!closedObject(presentation, "plan.presentation", allowedProperties, issues)) return;
  if (isV6 && presentation.fontPreset !== "Inter") {
    issues.push(issue("font_preset_invalid", "plan.presentation.fontPreset", "V6 requires a bundled font preset."));
  }
  if (!["Neutral", "Warm", "Cool", "Vibrant", "Muted"].includes(String(presentation.palette))) issues.push(issue("enum_unknown", "plan.presentation.palette", "Unknown presentation palette."));
  if (closedObject(presentation.captions, "plan.presentation.captions", ["layout", "preset"], issues)) {
    if (!["None", "LowerThird", "Center", "FullFrame"].includes(String(presentation.captions.layout))) issues.push(issue("enum_unknown", "plan.presentation.captions.layout", "Unknown caption layout."));
    if (!["none", "minimal", "emphasis"].includes(String(presentation.captions.preset))) issues.push(issue("enum_unknown", "plan.presentation.captions.preset", "Unknown caption preset."));
  }
  if (closedObject(presentation.transition, "plan.presentation.transition", ["kind", "durationFrames"], issues)) {
    if (!["Cut", "Dissolve", "Fade", "Wipe"].includes(String(presentation.transition.kind))) issues.push(issue("enum_unknown", "plan.presentation.transition.kind", "Unknown transition kind."));
    if (!Number.isInteger(presentation.transition.durationFrames) || Number(presentation.transition.durationFrames) < 0) issues.push(issue("transition_duration_invalid", "plan.presentation.transition.durationFrames", "Transition duration must be a non-negative frame count."));
  }
  if (closedObject(presentation.zoom, "plan.presentation.zoom", ["amount"], issues)
    && (typeof presentation.zoom.amount !== "number" || presentation.zoom.amount < 0 || presentation.zoom.amount > 0.25)) {
    issues.push(issue("zoom_invalid", "plan.presentation.zoom.amount", "Zoom amount must be between 0 and 0.25."));
  }
}

const editPlanV4SkillIds = new Set([
  "multi-clip-director", "semantic-story", "hook-builder", "smart-cut",
  "best-shot", "pacing-director", "speech-tightening", "caption-director",
  "visual-director", "smart-reframe", "audio-director",
]);

function validateV4Skills(skills: unknown[], issues: ValidationIssue[]): void {
  const found = new Set<string>();
  skills.forEach((skill, index) => {
    const path = `plan.skills[${index}]`;
    if (!isRecord(skill)) {
      issues.push(issue("skill_invalid", path, "Each skill audit entry must be an object."));
      return;
    }
    const idValid = requiredString(skill.id, `${path}.id`, issues);
    requiredString(skill.version, `${path}.version`, issues);
    if (idValid) {
      const id = String(skill.id);
      if (!editPlanV4SkillIds.has(id)) issues.push(issue("skill_unknown", `${path}.id`, "Skill audit contains an unknown skill."));
      else if (found.has(id)) issues.push(issue("skill_duplicate", `${path}.id`, "Skill audit IDs must be unique."));
      else found.add(id);
    }
    if (!["applied", "skipped", "unavailable"].includes(String(skill.status))) {
      issues.push(issue("skill_status_invalid", `${path}.status`, "Skill status must be applied, skipped or unavailable."));
    }
    if (!Array.isArray(skill.reasons)) {
      issues.push(issue("skill_reasons_required", `${path}.reasons`, "Skill reasons must be an array."));
      return;
    }
    skill.reasons.forEach((reason, reasonIndex) => {
      if (!isRecord(reason)) {
        issues.push(issue("skill_reason_invalid", `${path}.reasons[${reasonIndex}]`, "Skill reason must be an object."));
        return;
      }
      requiredString(reason.code, `${path}.reasons[${reasonIndex}].code`, issues);
      requiredString(reason.message, `${path}.reasons[${reasonIndex}].message`, issues);
    });
  });
  editPlanV4SkillIds.forEach((id) => {
    if (!found.has(id)) issues.push(issue("skill_missing", "plan.skills", `Skill audit is missing '${id}'.`));
  });
}

export function validateRenderRequest(value: unknown): ValidationIssue[] {
  const issues = unsupportedMusic(value);
  if (!isRecord(value)) return [issue("request_null", "$", "Render request must be an object.")];
  if (value.schemaVersion !== 1 && value.schemaVersion !== 2) issues.push(issue("schema_version", "schemaVersion", "Only schema versions 1 and 2 are supported."));
  requiredString(value.jobId, "jobId", issues);
  requiredString(value.variantId, "variantId", issues);
  requiredString(value.outputPath, "outputPath", issues);
  const encoding = value.encoding;
  if (!isRecord(encoding)) {
    issues.push(issue("encoding_missing", "encoding", "Encoding profile is required."));
  } else {
    if (!Number.isInteger(encoding.videoBitrateBitsPerSecond) || (encoding.videoBitrateBitsPerSecond as number) <= 0) {
      issues.push(issue("encoding_invalid", "encoding.videoBitrateBitsPerSecond", "Video bitrate must be a positive integer."));
    }
    if (!Number.isInteger(encoding.audioBitrateBitsPerSecond) || (encoding.audioBitrateBitsPerSecond as number) <= 0) {
      issues.push(issue("encoding_invalid", "encoding.audioBitrateBitsPerSecond", "Audio bitrate must be a positive integer."));
    }
  }
  validatePlan(value.plan, issues);
  if (isRecord(value.plan)) {
    if ((value.schemaVersion === 2) !== [3, 4, 5, 6, 7].includes(Number(value.plan.schemaVersion))) {
      issues.push(issue("contract_version_mismatch", "plan.schemaVersion", "RenderRequest V2 requires Edit Plan V3 through V7; legacy plans require RenderRequest V1."));
    }
    if (value.plan.jobId !== value.jobId) {
      issues.push(issue("plan_job_id_mismatch", "plan.jobId", "Plan jobId must match the render request jobId."));
    }
    if (value.plan.variantId !== value.variantId) {
      issues.push(issue("plan_variant_id_mismatch", "plan.variantId", "Plan variantId must match the render request variantId."));
    }
  }
  if (!Array.isArray(value.assets) || value.assets.length === 0) {
    issues.push(issue("assets_empty", "assets", "At least one local asset is required."));
  } else {
    const ids = new Set<string>();
    const audioPaths = new Set<string>();
    value.assets.forEach((asset, index) => {
      if (!isRecord(asset)) {
        issues.push(issue("asset_invalid", `assets[${index}]`, "Asset must be an object."));
        return;
      }
      if (value.schemaVersion === 2) {
        if (!requiredString(asset.sourceAssetId, `assets[${index}].sourceAssetId`, issues)
          || !requiredString(asset.videoPath, `assets[${index}].videoPath`, issues)) return;
        if (ids.has(asset.sourceAssetId)) issues.push(issue("asset_duplicate", `assets[${index}].sourceAssetId`, "Source asset IDs must be unique."));
        ids.add(asset.sourceAssetId);
        if (!isAbsolute(asset.videoPath)) issues.push(issue("asset_path_not_absolute", `assets[${index}].videoPath`, "Video path must be absolute."));
        if (asset.audioPath !== undefined && asset.audioPath !== null
          && (typeof asset.audioPath !== "string" || asset.audioPath.length === 0 || !isAbsolute(asset.audioPath))) {
          issues.push(issue("asset_path_not_absolute", `assets[${index}].audioPath`, "Audio path must be null or an absolute path."));
        } else if (typeof asset.audioPath === "string") {
          if (audioPaths.has(asset.audioPath)) {
            issues.push(issue("audio_asset_duplicate", `assets[${index}].audioPath`, "Each source must own its audio path."));
          }
          audioPaths.add(asset.audioPath);
        }
        const frameRate = asset.frameRate;
        if (!isRecord(frameRate)
          || !Number.isInteger(frameRate.numerator) || Number(frameRate.numerator) <= 0
          || !Number.isInteger(frameRate.denominator) || Number(frameRate.denominator) <= 0) {
          issues.push(issue("frame_rate_invalid", `assets[${index}].frameRate`, "A positive rational frame rate is required."));
        }
      } else {
        if (!requiredString(asset.id, `assets[${index}].id`, issues) || !requiredString(asset.path, `assets[${index}].path`, issues)) return;
        if (ids.has(asset.id)) issues.push(issue("asset_duplicate", `assets[${index}].id`, "Asset IDs must be unique."));
        ids.add(asset.id);
        if (!isAbsolute(asset.path)) issues.push(issue("asset_path_not_absolute", `assets[${index}].path`, "Asset paths must be absolute."));
      }
    });
    const plan = isRecord(value.plan) ? value.plan : undefined;
    const video = plan && isRecord(plan.video) && Array.isArray(plan.video.clips) ? plan.video.clips : [];
    const videoSegmentIds = new Set<string>();
    const usedSourceIds = new Set<string>();
    video.forEach((clip, index) => {
      if (isRecord(clip) && typeof clip.segmentId === "string") videoSegmentIds.add(clip.segmentId);
      const mapping = isRecord(clip) && isRecord(clip.mapping) ? clip.mapping : undefined;
      if (mapping && typeof mapping.masterAssetId === "string" && !ids.has(mapping.masterAssetId)) {
        issues.push(issue("asset_unknown", `plan.video.clips[${index}].mapping.masterAssetId`, `No asset is registered for Master '${mapping.masterAssetId}'.`));
      }
      if (isRecord(clip) && typeof clip.sourceAssetId === "string" && !ids.has(clip.sourceAssetId)) {
        issues.push(issue("asset_unknown", `plan.video.clips[${index}].sourceAssetId`, `No asset is registered for source '${clip.sourceAssetId}'.`));
      }
      if (isRecord(clip) && typeof clip.sourceAssetId === "string") usedSourceIds.add(clip.sourceAssetId);
    });
    if (value.schemaVersion === 2) {
      ids.forEach((id) => {
        if (!usedSourceIds.has(id)) issues.push(issue("asset_unused", "assets", `Source asset '${id}' is not used by any clip.`));
      });
    }
    const audio = plan && isRecord(plan.audio) && Array.isArray(plan.audio.sourceClips) ? plan.audio.sourceClips : [];
    audio.forEach((clip, index) => {
      if (isRecord(clip) && typeof clip.segmentId === "string" && !videoSegmentIds.has(clip.segmentId)) {
        issues.push(issue("segment_unknown", `plan.audio.sourceClips[${index}].segmentId`, `No video clip is registered for segment '${clip.segmentId}'.`));
      }
    });
    const v2Audio = plan && isRecord(plan.audio) ? plan.audio : undefined;
    if (v2Audio && typeof v2Audio.musicAssetId === "string" && !ids.has(v2Audio.musicAssetId)) {
      issues.push(issue("asset_unknown", "plan.audio.musicAssetId", `No asset is registered for music '${v2Audio.musicAssetId}'.`));
    }
  }
  return issues;
}
export async function validateAssetFiles(request: RenderRequest): Promise<ValidationIssue[]> {
  const issues: ValidationIssue[] = [];
  const paths = request.schemaVersion === 2
    ? request.assets.flatMap((asset, index) => [
      { path: asset.videoPath, name: asset.sourceAssetId, issuePath: `assets[${index}].videoPath` },
      ...(asset.audioPath ? [{ path: asset.audioPath, name: asset.sourceAssetId, issuePath: `assets[${index}].audioPath` }] : []),
    ])
    : request.assets.map((asset, index) => ({ path: asset.path, name: asset.id, issuePath: `assets[${index}].path` }));
  for (const item of paths) {
    try {
      await access(resolve(item.path));
    } catch {
      issues.push(issue("asset_missing", item.issuePath, `Asset does not exist: ${item.name}.`));
    }
  }
  return issues;
}
