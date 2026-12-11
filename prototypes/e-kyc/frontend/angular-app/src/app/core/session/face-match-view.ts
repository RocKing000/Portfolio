import { CheckResult } from '../models/api.models';

/**
 * Presentation of the backend's case-level face-match outcome. Display only: this file never decides, never computes or shows a
 * score or percentage, and never treats liveness and matching as one thing. The backend sends an outcome code and reason codes.
 */
export type FaceMatchViewState =
  | 'NOT_PERFORMED'
  | 'COMPARING'
  | 'MATCHED'
  | 'NOT_MATCHED'
  | 'MANUAL_REVIEW'
  | 'ERROR'
  | 'LEGACY_SIMULATED';

export interface FaceMatchView {
  state: FaceMatchViewState;
  headline: string;
  detail: string;
  /** Always false: no similarity, percentage or mock score is ever displayed for Phase 4 outcomes. */
  showScore: false;
}

export const COMPARING_FACES_TEXT = 'Comparing faces…';

const view = (state: FaceMatchViewState, headline: string, detail: string): FaceMatchView => ({ state, headline, detail, showScore: false });

export function faceMatchView(check: CheckResult | null | undefined, inProgress = false): FaceMatchView {
  if (inProgress) return view('COMPARING', COMPARING_FACES_TEXT, 'This takes a few seconds.');
  if (!check) return view('NOT_PERFORMED', 'Not performed', 'Your face is not compared with your document photos unless this check is switched on.');
  // A row without an outcome contract is the legacy simulated check: kept as it was, clearly labelled by the result panel.
  if (!check.outcomeCode) return view('LEGACY_SIMULATED', 'Simulated', check.summary ?? 'Simulated result');

  const reasons = check.reasonCodes ?? [];
  if (check.outcomeCode === 'MATCH') return view('MATCHED', 'Matched', 'Your face matched your document photos under the configured policy.');
  const noModel = ['MODEL_UNAVAILABLE', 'MODEL_NOT_APPROVED', 'THRESHOLD_NOT_CALIBRATED'].some((r) => reasons.includes(r));
  return view('MANUAL_REVIEW', noModel ? 'Unable to compare automatically' : 'Manual review required', 'A reviewer will look at this session. This is not a rejection.');
}
