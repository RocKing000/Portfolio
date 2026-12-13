import { CheckResult, FaceMatchOutcome } from '../models/api.models';
import { COMPARING_FACES_TEXT, faceMatchView } from './face-match-view';

function check(outcome: FaceMatchOutcome | null, patch: Partial<CheckResult> = {}): CheckResult {
  return {
    checkType: 'FACE_MATCH', station: 'BIOMETRIC_VERIFICATION', status: 'WARNING', score: null, threshold: null, summary: null, isMock: false,
    attempt: 1, createdAt: '2026-12-06T10:00:00Z', outcomeCode: outcome, reasonCodes: [], contractVersion: 'face-match-outcome/2.0', ...patch,
  };
}

describe('faceMatchView', () => {
  it('shows a progress message while comparing', () => {
    expect(faceMatchView(null, true)).toMatchObject({ state: 'COMPARING', headline: COMPARING_FACES_TEXT });
  });

  it('says "not performed" when no check exists', () => {
    expect(faceMatchView(null).state).toBe('NOT_PERFORMED');
    expect(faceMatchView(undefined).state).toBe('NOT_PERFORMED');
  });

  it('treats a missing model or an uncalibrated threshold as "unable to compare" and manual review, never a rejection', () => {
    for (const reason of ['MODEL_UNAVAILABLE', 'THRESHOLD_NOT_CALIBRATED']) {
      const v = faceMatchView(check('INCONCLUSIVE', { reasonCodes: [reason] }));
      expect(v.state).toBe('MANUAL_REVIEW');
      expect(v.headline).toBe('Unable to compare automatically');
      expect(v.detail).toContain('not a rejection');
    }
  });

  it('sends every outcome other than a match to a reviewer, never to a rejection or a recapture', () => {
    const outcomes: FaceMatchOutcome[] = ['NO_MATCH', 'INCONCLUSIVE', 'PORTRAIT_NOT_FOUND', 'FACE_NOT_FOUND', 'MULTIPLE_FACES', 'PROCESSING_ERROR', 'UNAVAILABLE'];
    for (const o of outcomes) {
      const v = faceMatchView(check(o));
      expect(v.state).toBe('MANUAL_REVIEW');
      expect(v.detail).toContain('not a rejection');
    }
  });

  it('reports a match only when the server says so', () => {
    expect(faceMatchView(check('MATCH'))).toMatchObject({ state: 'MATCHED', headline: 'Matched' });
  });

  it('keeps the old simulated check recognisable when there is no Phase 4 outcome', () => {
    const legacy = check(null, { score: 0.93, threshold: 0.8, isMock: true, status: 'PASSED', summary: 'Similarity 0.930', outcomeCode: undefined });
    expect(faceMatchView(legacy).state).toBe('LEGACY_SIMULATED');
  });

  it('never exposes a score, percentage or threshold for any outcome', () => {
    const outcomes: FaceMatchOutcome[] = ['MATCH', 'NO_MATCH', 'INCONCLUSIVE', 'PORTRAIT_NOT_FOUND', 'FACE_NOT_FOUND', 'MULTIPLE_FACES', 'PROCESSING_ERROR', 'UNAVAILABLE'];
    for (const o of outcomes) {
      const v = faceMatchView(check(o, { score: 0.97, threshold: 0.4 }));
      expect(v.showScore).toBe(false);
      expect(`${v.headline} ${v.detail}`).not.toMatch(/\d\s*%|0\.97|threshold|similarity|score/i);
    }
  });

  it('does not use liveness to influence the face-match view', () => {
    const fm = check('INCONCLUSIVE', { reasonCodes: ['MODEL_UNAVAILABLE'] });
    const withLiveConfirmed = faceMatchView(fm);
    expect(withLiveConfirmed).toEqual(faceMatchView(fm)); // pure function of the face-match check alone
    expect(faceMatchView.length).toBeLessThanOrEqual(2); // (check, inProgress): no liveness parameter exists
  });
});
