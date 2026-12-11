import { TestBed } from '@angular/core/testing';
import { BiometricReview } from '../../core/models/api.models';
import { BiometricReviewComponent } from './biometric-review.component';

function render(biometrics: BiometricReview): HTMLElement {
  const f = TestBed.createComponent(BiometricReviewComponent);
  f.componentRef.setInput('biometrics', biometrics);
  f.detectChanges();
  return f.nativeElement as HTMLElement;
}

const doc = (documentKey: string, outcome: BiometricReview['faceComparisons'][number]['outcome'], reasonCode: string) =>
  ({ documentKey, documentType: documentKey.split('_')[0], portraitStatus: 'FOUND', outcome, reasonCode });

describe('BiometricReview (reviewer view)', () => {
  it('shows only the achieved PAD score and the minimum', () => {
    const el = render({ pad: { achievedScore: 0.5, minimumScore: 0.8 }, faceComparisons: [] });
    expect(el.querySelector('[data-testid="pad-achieved"]')!.textContent).toContain('0.50');
    expect(el.querySelector('[data-testid="pad-minimum"]')!.textContent).toContain('0.80');
    expect(el.textContent).not.toMatch(/spoof|attack|model|fake/i);
  });

  it('says the PAD score is not available rather than showing a number', () => {
    const el = render({ pad: { achievedScore: null, minimumScore: 0.8 }, faceComparisons: [] });
    expect(el.querySelector('[data-testid="pad-achieved"]')!.textContent).toContain('Not available');
  });

  it('shows each document separately, names the one needing review and offers no score or editing', () => {
    const el = render({
      pad: null,
      faceComparisons: [
        doc('AADHAAR_ID', 'PASSED', 'AT_OR_ABOVE_THRESHOLD'),
        doc('PAN_ID', 'BELOW_THRESHOLD', 'BELOW_THRESHOLD'),
        doc('PASSPORT_ID', 'UNAVAILABLE', 'MODEL_UNAVAILABLE'),
      ],
    });
    const rows = Array.from(el.querySelectorAll('tbody tr')).map((r) => r.textContent!.replace(/\s+/g, ' ').trim());
    expect(rows).toHaveLength(3);
    expect(rows[0]).toContain('Met the minimum');
    expect(rows[1]).toContain('PAN_ID');
    expect(rows[1]).toContain('needs your review');
    expect(rows[2]).toContain('no approved matching model');
    expect(el.textContent).not.toMatch(/\d+\.\d+|%/);
    expect(el.querySelector('input, select, textarea, button')).toBeNull();
    expect(el.querySelector('[data-testid="pad-score"]')).toBeNull();
  });
});
