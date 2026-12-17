import { describe, expect, it } from 'vitest';
import { guidanceFor } from './camera-guidance';
import { CameraContext, CameraState } from './camera-state-machine';

// Non-production release: applicant-facing text must not call a real but unevaluated check "simulated",
// must not present liveness as proof, and must not describe the demonstration result as verified.
describe('applicant guidance stays honest about what each step is', () => {
  const ctx = {} as Readonly<CameraContext>;
  const text = (s: CameraState) => {
    const g = guidanceFor(s, ctx);
    return `${g.headline} ${g.tips.join(' ')} ${g.operation ?? ''}`.toLowerCase();
  };

  it('does not describe real OCR or liveness as simulated', () => {
    expect(text('OCR_PROCESSING' as CameraState)).not.toContain('simulated');
    expect(text('LIVENESS_CHECK' as CameraState)).not.toContain('simulated');
  });

  it('says liveness is not proof and no authenticity check exists', () => {
    expect(text('LIVENESS_CHECK' as CameraState)).toContain('not proof');
    expect(text('DOCUMENT_VALIDATION' as CameraState)).toContain('no issuer or authenticity check');
  });

  it('labels the final result as a non-production demonstration, not a verified result', () => {
    const t = text('COMPLETED' as CameraState);
    expect(t).toContain('non-production');
    expect(t).toContain('not a verified kyc result');
  });
});
