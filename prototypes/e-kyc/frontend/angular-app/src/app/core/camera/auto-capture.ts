/**
 * Automatic capture: the cheap, on-device half. A small grayscale sample of the video says whether there is light, something
 * with detail and a steady picture. Only then is one full frame sent to the server, which checks framing, quality and what the
 * page is before anything is uploaded as evidence.
 */
import { InjectionToken } from '@angular/core';

export interface AutoCaptureOptions {
  sampleMs: number;
  /** Consecutive steady samples needed before a frame is checked. */
  stableSamples: number;
  /** Pause after a frame the server would not accept. */
  retryMs: number;
  /** Pause after the checking service could not be reached. */
  unavailableMs: number;
  /**
   * After a capture, how long an unchanged picture is ignored. Front and back of a card can look alike at thumbnail size,
   * so after this the server decides; it refuses a front shown again as a back.
   */
  rearmMs: number;
  /** Looking longer than this at one page or photo without a capture offers the manual shutter. */
  timeoutMs: number;
  /**
   * The manual shutter, offered only after timeoutMs; automatic capture keeps looking while it is shown (owner-approved).
   * Off: automatic capture stops at timeoutMs and waits for "Try again".
   */
  manualFallback: boolean;
}

export const AUTO_CAPTURE_OPTIONS = new InjectionToken<AutoCaptureOptions>('AUTO_CAPTURE_OPTIONS', {
  providedIn: 'root',
  factory: () => ({ sampleMs: 300, stableSamples: 3, retryMs: 1500, unavailableMs: 4000, rearmMs: 3000, timeoutMs: 90_000, manualFallback: true }),
});

export type AutoPhase = 'preparing' | 'detecting' | 'aligning' | 'checking' | 'capturing' | 'retake' | 'technical' | 'timeout';

export const PHASE_LABELS: Record<AutoPhase, string> = {
  preparing: 'Preparing camera',
  detecting: 'Looking',
  aligning: 'Hold steady',
  checking: 'Checking image quality',
  capturing: 'Capturing automatically',
  retake: 'Adjust and hold still',
  technical: 'Technical problem',
  timeout: 'Not captured yet',
};

export interface FrameSample {
  /** Grayscale pixels, row by row. */
  data: Uint8ClampedArray;
  width: number;
  height: number;
}

export interface FrameStats {
  brightness: number;
  contrast: number;
  /** Coarse thumbnail used to notice movement and a page that has not been changed. */
  signature: number[];
}

const SIG_W = 32;
const SIG_H = 18;

/** Mean difference (0-255) above which the picture is still moving. */
export const MOVING_ABOVE = 6;
/** Mean difference that shows the page was turned or changed, so the next one can be looked for at once. */
export const CHANGED_ABOVE = 10;

export function analyseFrame({ data, width, height }: FrameSample): FrameStats {
  let sum = 0;
  let squares = 0;
  for (const v of data) {
    sum += v;
    squares += v * v;
  }
  const n = data.length || 1;
  const brightness = sum / n;
  const contrast = Math.sqrt(Math.max(0, squares / n - brightness * brightness));
  const totals = new Array<number>(SIG_W * SIG_H).fill(0);
  const counts = new Array<number>(SIG_W * SIG_H).fill(0);
  for (let y = 0; y < height; y++) {
    const row = Math.floor((y * SIG_H) / height) * SIG_W;
    for (let x = 0; x < width; x++) {
      const cell = row + Math.floor((x * SIG_W) / width);
      totals[cell] += data[y * width + x];
      counts[cell]++;
    }
  }
  return { brightness, contrast, signature: totals.map((t, i) => t / (counts[i] || 1)) };
}

export function difference(a: number[], b: number[]): number {
  let total = 0;
  for (let i = 0; i < a.length; i++) total += Math.abs(a[i] - b[i]);
  return total / (a.length || 1);
}

/** What stops this sample from being worth checking, or null. Deliberately lenient: the server decides. */
export function localIssue(stats: FrameStats, previous: FrameStats | null): string | null {
  if (stats.brightness < 40) return 'TOO_DARK';
  if (stats.brightness > 238) return 'OVEREXPOSED';
  if (stats.contrast < 12) return 'NOTHING_IN_VIEW';
  if (!previous || difference(stats.signature, previous.signature) > MOVING_ABOVE) return 'MOVING';
  return null;
}

const MESSAGES: Record<string, string> = {
  TOO_DARK: 'It is too dark. Move to better light.',
  POOR_LIGHT: 'The light is poor. Face a light source and avoid strong light behind you.',
  OVEREXPOSED: 'It is too bright. Reduce the light or tilt away from it.',
  LOW_CONTRAST: 'The picture is washed out. Use a darker background and even light.',
  NOTHING_IN_VIEW: 'Nothing to capture yet.',
  MOVING: 'Hold still.',
  BLURRY: 'The picture is blurred. Hold still and move a little closer.',
  GLARE: 'There is glare. Tilt slightly away from the light.',
  LOW_RESOLUTION: 'The camera picture is too small. Move closer.',
  CUT_OFF: 'Part of the page is outside the picture. Fit all four corners inside the frame.',
  TOO_FAR: 'Move closer so the document fills the frame.',
  NO_DOCUMENT_TEXT: 'No document text is readable. Place the document in the frame.',
  DOCUMENT_NOT_RECOGNISED: 'The document is not recognised yet. Check it is the one asked for, flat and fully visible.',
  WRONG_DOCUMENT: 'This looks like a different document. Show the one named above.',
  WRONG_PAGE: 'This looks like a different page. Show the page named above.',
  SAME_PAGE_AS_BEFORE: 'That page is already captured. Show the other page.',
  NO_FACE: 'No face found. Look at the camera.',
  MULTIPLE_FACES: 'More than one face is in view. Only you should be in the picture.',
  FACE_TOO_SMALL: 'Move closer to the camera.',
  FACE_TOO_LARGE: 'Move a little further away.',
  OFF_CENTRE: 'Move your face to the centre of the oval.',
  HEAD_TILTED: 'Hold your head upright.',
};

export function issueMessage(code: string): string {
  return MESSAGES[code] ?? 'The picture cannot be used yet. Adjust the position and light.';
}
