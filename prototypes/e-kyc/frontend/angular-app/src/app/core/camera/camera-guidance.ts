import { CameraContext, CameraState } from './camera-state-machine';

export type OverlayKind = 'none' | 'document' | 'face';

export interface Guidance {
  /** Short line shown over the camera. */
  headline: string;
  /** Bullet tips for the current step panel. */
  tips: string[];
  overlay: OverlayKind;
  /** Name of the server operation in progress, if any. */
  operation: string | null;
}

const DOC_TIPS = [
  'Place the document on a flat, dark surface.',
  'Fit all four corners inside the frame.',
  'Avoid glare and shadows; hold the camera steady.',
];
const FACE_TIPS = [
  'Face the camera directly with a neutral expression.',
  'Keep your whole face inside the oval.',
  'Use even lighting; avoid bright light behind you.',
];

export function guidanceFor(state: CameraState, ctx: Readonly<CameraContext>): Guidance {
  switch (state) {
    case 'INITIALIZING':
      return { headline: 'Press Start Capture to begin', tips: ['You will need your identity document and about 2 minutes.', 'Your browser will ask for camera permission.'], overlay: 'none', operation: null };
    case 'CAMERA_PERMISSION_REQUIRED':
      return { headline: 'Waiting for camera permission…', tips: ['Click "Allow" in the browser prompt to use your camera.'], overlay: 'none', operation: 'Requesting camera access' };
    case 'CAMERA_READY':
      return { headline: 'Camera ready', tips: ['Starting your verification journey…'], overlay: 'none', operation: 'Starting session' };
    case 'DOCUMENT_CAPTURE_PREPARATION':
      return { headline: 'Get your identity document ready', tips: DOC_TIPS, overlay: 'document', operation: null };
    case 'DOCUMENT_FRONT_CAPTURE':
      return { headline: 'Position the FRONT of your document in the frame', tips: DOC_TIPS, overlay: 'document', operation: null };
    case 'DOCUMENT_FRONT_PREVIEW':
      return { headline: 'Check the front image is sharp and readable', tips: ['All text should be legible and corners visible.', ctx.requireBackSide ? 'Next you will capture the back side.' : 'Confirm to continue.'], overlay: 'none', operation: null };
    case 'DOCUMENT_BACK_CAPTURE':
      return { headline: 'Turn the document over and capture the BACK', tips: DOC_TIPS, overlay: 'document', operation: null };
    case 'DOCUMENT_BACK_PREVIEW':
      return { headline: 'Check the back image is sharp and readable', tips: ['All text should be legible and corners visible.'], overlay: 'none', operation: null };
    case 'DOCUMENT_CAPTURE_COMPLETED':
      return { headline: 'Uploading document images…', tips: ['Images are sent over a local connection only.'], overlay: 'none', operation: 'Uploading images' };
    case 'OCR_PROCESSING':
      return { headline: 'Reading your document…', tips: ['Text is read by a real engine that has not been evaluated. Non-production build.'], overlay: 'none', operation: 'Reading text (not evaluated)' };
    case 'DOCUMENT_VALIDATION':
      return { headline: 'Validating your document…', tips: ['Document checks run, but no issuer or authenticity check is available. Non-production build.'], overlay: 'none', operation: 'Document validation (no authenticity check)' };
    case 'SELFIE_PREPARATION':
      return { headline: 'Next: take a selfie', tips: FACE_TIPS, overlay: 'face', operation: null };
    case 'SELFIE_CAPTURE':
      return { headline: 'Centre your face in the oval', tips: FACE_TIPS, overlay: 'face', operation: null };
    case 'SELFIE_PREVIEW':
      return { headline: 'Check your selfie is clear', tips: ['Your face should be fully visible and in focus.'], overlay: 'none', operation: null };
    case 'FACE_MATCHING':
      return { headline: 'Comparing your selfie with the document photo…', tips: ['Anything that cannot be confirmed automatically goes to a reviewer.'], overlay: 'none', operation: 'Face matching' };
    case 'LIVENESS_CHECK':
      return { headline: 'Checking liveness…', tips: ['The head-movement challenge is observed. It is not proof that a live person is present. Non-production build.'], overlay: 'none', operation: 'Liveness challenge (not proof)' };
    case 'FINAL_PROCESSING':
      return { headline: 'Preparing your result…', tips: [], overlay: 'none', operation: 'Final processing' };
    case 'COMPLETED':
      return { headline: 'Journey complete', tips: ['Your non-production demonstration result is shown on the right. It is not a verified KYC result.'], overlay: 'none', operation: null };
    case 'RETRY_REQUIRED':
      return { headline: 'Let’s try that again', tips: [ctx.retryMessage ?? 'The previous capture could not be used.'], overlay: 'none', operation: null };
    case 'ERROR':
      return { headline: 'Something went wrong', tips: [ctx.lastError ?? 'An unexpected error occurred.'], overlay: 'none', operation: null };
  }
}
