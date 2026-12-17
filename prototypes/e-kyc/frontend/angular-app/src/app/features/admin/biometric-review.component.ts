import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { BiometricAttempt, BiometricReview, ComparisonOutcome } from '../../core/models/api.models';

/**
 * What a reviewer is shown about the biometric checks: the PAD score with its minimum, and for each document whether the
 * face comparison met the minimum. Face comparisons carry no score (display policy not yet approved). Read-only.
 */
@Component({
  selector: 'app-biometric-review',
  imports: [DecimalPipe],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <section class="card" data-testid="biometric-review">
      <div class="card-header"><h2>Biometric checks</h2><span class="muted">liveness, PAD and face matching are separate checks</span></div>
      @if (biometrics().currentAttempt; as now) {
        <p class="attempt" data-testid="current-attempt">
          <strong>Current attempt: {{ now.number }}</strong>, {{ attemptText(now) }}
          @if (!biometrics().pad) { <span class="muted"> No result of this attempt applies to the selfie held.</span> }
        </p>
      }
      @if (biometrics().pad; as pad) {
        <dl class="pad" data-testid="pad-score">
          <dt>Achieved PAD score</dt><dd data-testid="pad-achieved">{{ pad.achievedScore !== null ? (pad.achievedScore | number: '1.2-2') : 'Not available' }}</dd>
          <dt>Minimum acceptable PAD score</dt><dd data-testid="pad-minimum">{{ pad.minimumScore | number: '1.2-2' }}</dd>
        </dl>
      }
      @if (biometrics().faceComparisons.length) {
        <div class="table-wrap"><table class="table" data-testid="face-comparisons">
          <thead><tr><th>Document</th><th>Type</th><th>Photograph on the document</th><th>Face compared with selfie</th></tr></thead>
          <tbody>
            @for (c of biometrics().faceComparisons; track c.documentKey) {
              <tr [attr.data-outcome]="c.outcome">
                <td>{{ c.documentKey === 'DOCUMENT' ? 'Identity document' : c.documentKey }}</td>
                <td>{{ c.documentType.replaceAll('_', ' ') }}</td>
                <td data-testid="portrait-status">{{ portraitText(c.portraitStatus) }}</td>
                <td data-testid="comparison-result">
                  @if (c.current === false) {
                    <strong>Earlier result, does not apply now.</strong>
                    <span class="muted"> It was: {{ comparisonText(c.outcome, c.reasonCode).toLowerCase() }}</span>
                  } @else {
                    {{ comparisonText(c.outcome, c.reasonCode) }}
                  }
                </td>
              </tr>
            }
          </tbody>
        </table></div>
      }
      @if (biometrics().earlierAttempts?.length) {
        <details class="history" data-testid="earlier-attempts">
          <summary>Earlier attempts (history, not part of the current decision)</summary>
          <ul>
            @for (a of biometrics().earlierAttempts; track a.number) {
              <li>Attempt {{ a.number }}, {{ attemptText(a) }}
                @if (a.pad) { PAD score then: {{ a.pad.achievedScore !== null ? (a.pad.achievedScore | number: '1.2-2') : 'not available' }} }
              </li>
            }
          </ul>
        </details>
      }
    </section>
  `,
  styles: `
    .pad { display: grid; grid-template-columns: max-content max-content; gap: 4px 16px; margin: 0; padding: 12px 16px; }
    .pad dt { color: var(--c-muted); }
    .pad dd { margin: 0; font-weight: 600; }
    .attempt, .history { margin: 0; padding: 8px 16px; font-size: 12.5px; }
  `,
})
export class BiometricReviewComponent {
  readonly biometrics = input.required<BiometricReview>();

  /** Where an attempt got to. Finishing an attempt is not passing it. */
  attemptText(a: BiometricAttempt): string {
    switch (a.state) {
      case 'ISSUED': return 'started, not finished.';
      case 'PROCESSING': return 'being measured.';
      case 'EXPIRED': return 'ran out of time.';
      default: return 'finished.';
    }
  }

  /** What was found on the document. Locating a photograph says nothing about whether the document is genuine. */
  portraitText(status: string | null): string {
    switch (status) {
      case 'FOUND': return 'Located';
      case 'NOT_FOUND': return 'Not found';
      case 'MULTIPLE_FACES': return 'More than one face, unclear which is the holder';
      case 'POOR_QUALITY': return 'Located, too poor to use';
      case 'UNSUPPORTED_LAYOUT': return 'Page layout not supported';
      case 'UNREADABLE': return 'Image could not be read';
      case 'FAILED': return 'Not looked for, processing failed';
      default: return 'Not looked for';
    }
  }

  /** Plain words for a comparison result. */
  comparisonText(outcome: ComparisonOutcome, reason: string): string {
    switch (outcome) {
      case 'PASSED': return 'Met the minimum';
      case 'BELOW_THRESHOLD': return 'Below the minimum, needs your review';
      case 'NO_PORTRAIT': return 'No usable portrait found, needs your review';
      case 'NOT_APPLICABLE': return 'No portrait expected on this document';
      case 'INCONCLUSIVE':
        return reason.includes('SELFIE') || reason === 'FACE_NOT_FOUND'
          ? 'Selfie not usable, needs your review'
          : 'Document photo not usable, needs your review';
      default:
        return reason === 'MODEL_UNAVAILABLE' || reason === 'MODEL_NOT_APPROVED' || reason === 'THRESHOLD_NOT_CALIBRATED'
          ? 'Not compared (no approved matching model), needs your review'
          : 'Could not be compared, needs your review';
    }
  }
}
