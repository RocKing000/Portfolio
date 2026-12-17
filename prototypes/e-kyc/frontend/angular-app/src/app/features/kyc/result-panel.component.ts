import { DecimalPipe, DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { KycResult } from '../../core/models/api.models';
import { faceMatchView } from '../../core/session/face-match-view';
import { IconComponent } from '../../shared/components/icon.component';
import { StatusBadgeComponent } from '../../shared/components/status-badge.component';
import { OcrResultComponent } from './ocr-result.component';

const OUTCOME_TEXT: Record<string, { title: string; tone: string }> = {
  DEMO_PASSED: { title: 'Demo checks passed', tone: 'success' },
  MANUAL_REVIEW: { title: 'Manual review required', tone: 'warning' },
  DEMO_FAILED: { title: 'Demo checks failed', tone: 'danger' },
  CANCELLED: { title: 'Session cancelled', tone: 'neutral' },
  EXPIRED: { title: 'Session expired', tone: 'neutral' },
  REVIEW_APPROVED: { title: 'Approved by a reviewer (demo)', tone: 'success' },
  REVIEW_REJECTED: { title: 'Rejected by a reviewer (demo)', tone: 'danger' },
  PENDING: { title: 'Result pending', tone: 'neutral' },
};

/**
 * Final demo verification result. Document text comes from local OCR (labelled "text extracted, not verified");
 * face match, liveness and fraud checks are simulated and labelled as such.
 */
@Component({
  selector: 'app-result-panel',
  imports: [IconComponent, StatusBadgeComponent, OcrResultComponent, DecimalPipe, DatePipe],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @let r = result();
    <section class="card result" aria-labelledby="result-title" data-testid="result-panel">
      <div class="demo-ribbon"><app-icon name="alert" [size]="14" /> DEMO RESULT · NOT AN IDENTITY VERIFICATION</div>

      <div class="outcome" [attr.data-tone]="outcome().tone">
        <span class="eyebrow">Overall outcome</span>
        <h2 id="result-title">{{ outcome().title }}</h2>
        <div class="meta">
          <app-status-badge [status]="r.status" />
          @if (r.reviewStatus === 'PENDING') { <app-status-badge status="MANUAL_REVIEW" text="AWAITING REVIEW" /> }
          @else if (r.reviewStatus === 'APPROVED' || r.reviewStatus === 'REJECTED') {
            <app-status-badge [status]="r.reviewStatus" [text]="'REVIEW ' + r.reviewStatus" />
          } @else if (r.manualReviewRequired) { <app-status-badge status="MANUAL_REVIEW" text="REVIEW REQUIRED" /> }
        </div>
        @if (r.approvedByException) {
          <p class="review-note" data-testid="approved-by-exception">Approved as an exception by two reviewers. Not every automated check passed, and those results are unchanged. An exception verifies nothing.</p>
        }
        @if (r.reviewStatus === 'PENDING') {
          <p class="review-note" data-testid="awaiting-review">A reviewer will look at your session. Keep this tab open to see the decision.</p>
        }
      </div>

      <dl class="facts">
        <div><dt>Session</dt><dd class="mono">{{ r.reference }}</dd></div>
        <div><dt>Session ID</dt><dd class="mono small">{{ r.sessionId }}</dd></div>
        <div><dt>Document type</dt><dd>{{ r.documentType ?? '-' }}</dd></div>
        <div><dt>Workflow version</dt><dd>v{{ r.workflowVersion }}</dd></div>
        @if (r.completedAt) { <div><dt>Completed</dt><dd>{{ r.completedAt | date: 'medium' }}</dd></div> }
      </dl>

      @if (r.ocr; as ocr) {
        <app-ocr-result [ocr]="ocr" [sessionId]="r.sessionId" [allowUnmask]="allowUnmask()" />
      } @else if (r.extractedFields.length) {
        <!-- Sessions processed before Phase 2 (or with OCR disabled): simulated values, identifiers masked by the API. -->
        <h3>Extracted information <span class="sim">mock OCR · demo data</span></h3>
        <table class="table fields">
          <tbody>
            @for (f of r.extractedFields; track f.field + f.side) {
              <tr>
                <th scope="row">{{ prettify(f.field) }}</th>
                <td>{{ f.value }}</td>
                <td class="conf">{{ f.confidence !== null ? (f.confidence * 100 | number: '1.0-0') + '%' : '' }}</td>
              </tr>
            }
          </tbody>
        </table>
      }

      <h3>Biometric checks @if (r.faceMatch?.isMock || r.liveness?.isMock) { <span class="sim">mock services</span> }</h3>
      <div class="bio">
        <div class="metric" [attr.data-status]="r.faceMatch?.isMock ? 'SIMULATED' : r.faceMatch?.status ?? 'SKIPPED'">
          <span class="eyebrow">Face match</span>
          @if (r.faceMatch; as fm) {
            @if (fm.outcomeCode) {
              <!-- Phase 4: the backend's outcome only. No score, percentage or threshold is ever shown, and this is independent of liveness. -->
              <strong data-testid="face-match-headline">{{ faceMatch().headline }}</strong>
              <span class="muted" data-testid="face-match-detail">{{ faceMatch().detail }}</span>
            } @else {
            <strong>{{ (fm.score ?? 0) * 100 | number: '1.0-1' }}%</strong>
            <span class="muted">threshold {{ (fm.threshold ?? 0) * 100 | number: '1.0-0' }}% · {{ fm.isMock ? 'SIMULATED' : fm.status }}</span>
            }
          } @else { <strong>-</strong><span class="muted">not performed · your face is not compared with your document photo in this build</span> }
        </div>
        <div class="metric" [attr.data-status]="r.liveness?.isMock ? 'SIMULATED' : r.liveness?.status ?? 'SKIPPED'">
          <span class="eyebrow">Liveness</span>
          @if (r.liveness; as lv) {
            @if (lv.score !== null) {
              <strong>{{ lv.score * 100 | number: '1.0-1' }}%</strong>
              <span class="muted">threshold {{ (lv.threshold ?? 0) * 100 | number: '1.0-0' }}% · {{ lv.isMock ? 'SIMULATED' : lv.status }}</span>
            } @else {
              <!-- Phase 3 liveness: outcome and reason codes only. No score is shown and nothing here is an identity match. -->
              <strong data-testid="liveness-summary">{{ lv.summary }}</strong>
            }
          } @else { <strong>-</strong><span class="muted">not performed</span> }
        </div>
      </div>

      @if (r.warnings.length) {
        <h3>Warnings</h3>
        <ul class="warnings">
          @for (w of r.warnings; track $index) { <li><app-icon name="alert" [size]="14" />{{ w }}</li> }
        </ul>
      }

      <p class="disclaimer">{{ r.disclaimer }}</p>
    </section>
  `,
  styles: `
    .result { overflow: hidden; }
    .demo-ribbon { display: flex; gap: 6px; align-items: center; justify-content: center; padding: 6px 10px; font-size: 10.5px; font-weight: 800; letter-spacing: .08em; background: repeating-linear-gradient(135deg, #fff3d6 0 10px, #ffe9b8 10px 20px); color: #92400e; border-bottom: 1px solid #fcd9a5; }
    .outcome { padding: 16px 18px 12px; border-bottom: 1px solid var(--c-border); }
    .outcome h2 { font-size: 22px; margin: 4px 0 8px; }
    .outcome[data-tone='success'] h2 { color: var(--c-success); }
    .outcome[data-tone='warning'] h2 { color: var(--c-warning); }
    .outcome[data-tone='danger'] h2 { color: var(--c-danger); }
    .meta { display: flex; gap: 6px; flex-wrap: wrap; }
    .facts { display: grid; grid-template-columns: 1fr 1fr; gap: 10px 16px; margin: 0; padding: 14px 18px; }
    .facts dt { font-size: 11px; color: var(--c-muted); font-weight: 600; text-transform: uppercase; letter-spacing: .05em; }
    .facts dd { margin: 0; font-weight: 600; }
    .small { font-size: 11px; word-break: break-all; }
    h3 { font-size: 13px; padding: 10px 18px 6px; display: flex; align-items: center; gap: 8px; }
    .sim { font-size: 9.5px; font-weight: 800; letter-spacing: .08em; text-transform: uppercase; padding: 2px 6px; border-radius: 4px; background: var(--c-warning-50); color: var(--c-warning); }
    .fields th { text-transform: none; letter-spacing: 0; font-size: 12px; font-weight: 600; background: none; width: 38%; color: var(--c-muted); border-bottom: 1px solid var(--c-border); }
    .fields td { font-weight: 600; }
    .conf { text-align: right; color: var(--c-muted); font-weight: 500 !important; font-size: 12px; }
    .table { margin: 0 2px; width: calc(100% - 4px); }
    .bio { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1fr); gap: 10px; padding: 4px 18px 8px; }
    .metric { display: flex; flex-direction: column; gap: 2px; padding: 10px 12px; border-radius: 8px; border: 1px solid var(--c-border); background: var(--c-surface-2); }
    .metric strong { font-size: 20px; overflow-wrap: anywhere; }
    .metric[data-status='PASSED'] strong { color: var(--c-success); }
    .metric[data-status='FAILED'] strong { color: var(--c-danger); }
    .metric .muted { font-size: 11.5px; }
    .warnings { list-style: none; margin: 0; padding: 0 18px; display: flex; flex-direction: column; gap: 4px; font-size: 12.5px; color: #92400e; }
    .warnings li { display: flex; gap: 6px; align-items: flex-start; }
    .warnings app-icon { margin-top: 3px; flex: none; }
    .review-note { margin: 8px 0 0; font-size: 12.5px; color: var(--c-muted); }
    .disclaimer { margin: 12px 18px 16px; padding: 10px 12px; border-radius: 8px; background: var(--c-surface-2); font-size: 12px; color: var(--c-muted); }
  `,
})
export class ResultPanelComponent {
  readonly result = input.required<KycResult>();
  /** Admin screens: offer the audited "show full number" action (enforced server-side for Administrators). */
  readonly allowUnmask = input(false);
  /** Phase 4 face-match presentation of the backend outcome (never a score; independent of liveness). */
  readonly faceMatch = computed(() => faceMatchView(this.result().faceMatch));
  readonly outcome = computed(() => OUTCOME_TEXT[this.result().outcome] ?? OUTCOME_TEXT['PENDING']);

  prettify(field: string): string {
    return field.replace(/([A-Z])/g, ' $1').replace(/^\w/, (c) => c.toUpperCase());
  }
}
