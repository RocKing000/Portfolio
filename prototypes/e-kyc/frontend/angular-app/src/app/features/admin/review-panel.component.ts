import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { ReviewApiService } from '../../core/api/api.services';
import { ApiError, OcrResult, ReviewAction, ReviewRecord, ReviewStatus, SessionStatus } from '../../core/models/api.models';
import { IconComponent } from '../../shared/components/icon.component';
import { StatusBadgeComponent } from '../../shared/components/status-badge.component';

const ACTION_LABEL: Record<ReviewAction, string> = {
  COMMENT: 'Comment',
  APPROVE: 'Approved',
  REJECT: 'Rejected',
  REQUEST_INFO: 'Requested information',
};

/**
 * Reviewer workspace on the session detail page: decision form (approve or reject, each with a comment), free comments
 * and the immutable review history. Extracted values cannot be edited.
 */
@Component({
  selector: 'app-review-panel',
  imports: [FormsModule, DatePipe, IconComponent, StatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <section class="card review" data-testid="review-panel">
      <div class="card-header">
        <h2><app-icon name="inbox" [size]="18" /> Manual review</h2>
        <app-status-badge [status]="reviewStatus()" [text]="reviewLabel()" />
      </div>

      <div class="body">
        @if (canDecide()) {
          <p class="lead">The automated (simulated) checks flagged this session. Inspect the evidence, extracted data and checks, then decide.</p>
        } @else if (reviewStatus() === 'INFO_REQUESTED') {
          <p class="lead">Waiting for the applicant to provide the requested information. The session returns to the queue afterwards.</p>
        }

        <label class="field">
          <span>Reviewer comment <em>(internal, required)</em></span>
          <textarea class="input" rows="3" maxlength="2000" [(ngModel)]="comment" name="comment" data-testid="review-comment"
                    placeholder="What did you check and why did you decide this way?"></textarea>
        </label>

        @if (canDecide() && licenceExpired()) {
          <div class="alert alert-danger" role="alert" data-testid="review-expired">
            <strong>Driving licence expired.</strong> An expired licence cannot be approved (rule R1), and this status cannot be
            overridden. Reject the session or request a different, valid document.
          </div>
        } @else if (canDecide() && expiryUnresolved()) {
          <div class="alert alert-warning" role="alert" data-testid="review-expiry-unresolved">
            <strong>Licence expiry not established.</strong> This case cannot be approved, and values read from a document are never
            typed in by hand. Reject it.
          </div>
        }

        @if (error()) { <div class="alert alert-danger" role="alert">{{ error() }}</div> }
        @if (done()) { <div class="alert alert-success" role="status">{{ done() }}</div> }

        <div class="actions">
          @if (canDecide()) {
            <button type="button" class="btn btn-success" (click)="submit('APPROVE')" [disabled]="busy() || licenceExpired() || expiryUnresolved()"
                    [title]="licenceExpired() ? 'An expired driving licence cannot be approved' : expiryUnresolved() ? 'The licence expiry is not established' : ''" data-testid="review-approve">
              <app-icon name="check" [size]="16" /> Approve
            </button>
            <button type="button" class="btn btn-danger" (click)="submit('REJECT')" [disabled]="busy()" data-testid="review-reject">
              <app-icon name="x" [size]="16" /> Reject
            </button>
          }
          <span class="grow"></span>
          <button type="button" class="btn btn-ghost" (click)="submit('COMMENT')" [disabled]="busy()" data-testid="review-add-comment">Add comment only</button>
        </div>
        <p class="fine">Approval does not turn simulated checks into an identity verification; outcomes stay labelled as demo.</p>
      </div>

      <div class="history">
        <h3>Review history <span class="muted">· append-only</span></h3>
        <ol data-testid="review-history">
          @for (r of history(); track r.id) {
            <li [attr.data-action]="r.action">
              <div class="row1">
                <strong>{{ actionLabel(r.action) }}</strong>
                @if (r.recaptureTarget) { <span class="muted">· {{ r.recaptureTarget.toLowerCase() }} recapture</span> }
                <span class="muted">· round {{ r.round }} · {{ r.reviewerName }} · {{ r.createdAt | date: 'medium' }}</span>
              </div>
              <p class="comment">{{ r.comment }}</p>
              @if (r.applicantMessage) { <p class="to-applicant"><span class="muted">To applicant:</span> {{ r.applicantMessage }}</p> }
              @if (r.statusBefore !== r.statusAfter) {
                <p class="muted small">{{ r.statusBefore }} → {{ r.statusAfter }} · {{ r.outcomeAfter }}</p>
              }
            </li>
          } @empty { <li class="muted">No review actions yet.</li> }
        </ol>
      </div>
    </section>
  `,
  styles: `
    .review { border-top: 3px solid var(--c-warning); }
    .card-header h2 { display: flex; align-items: center; gap: 8px; }
    .body { padding: 12px 16px 14px; display: flex; flex-direction: column; gap: 10px; }
    .lead { margin: 0; font-size: 13px; color: var(--c-text-2); }
    .field { display: flex; flex-direction: column; gap: 4px; font-size: 12.5px; font-weight: 600; }
    .field em { font-weight: 400; color: var(--c-muted); font-style: normal; }
    textarea.input { resize: vertical; min-height: 70px; font-family: inherit; }
    .actions { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; }
    .grow { flex: 1; }
    .btn-danger { background: var(--c-danger); border-color: var(--c-danger); color: #fff; }
    .fine { margin: 0; font-size: 11.5px; color: var(--c-muted); }
    .history { border-top: 1px solid var(--c-border); padding: 10px 16px 14px; }
    .history h3 { font-size: 13px; margin: 0 0 8px; }
    ol { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 8px; }
    li { padding: 8px 10px; border-radius: 8px; background: var(--c-surface-2); border-left: 3px solid var(--c-pending); font-size: 12.5px; }
    li[data-action='APPROVE'] { border-left-color: var(--c-success); }
    li[data-action='REJECT'] { border-left-color: var(--c-danger); }
    li[data-action='REQUEST_INFO'] { border-left-color: var(--c-warning); }
    .comment { margin: 4px 0 0; white-space: pre-wrap; }
    .to-applicant { margin: 4px 0 0; }
    .small { font-size: 11.5px; margin: 4px 0 0; }
  `,
})
export class ReviewPanelComponent {
  private readonly api = inject(ReviewApiService);

  readonly sessionId = input.required<string>();
  readonly sessionStatus = input.required<SessionStatus>();
  readonly reviewStatus = input.required<ReviewStatus>();
  readonly history = input.required<ReviewRecord[]>();
  /** Current OCR result of the session (expiry status of a driving licence, rule R1). */
  readonly ocr = input<OcrResult | null>(null);
  /** Emitted after every successful action so the page reloads the session. */
  readonly changed = output<ReviewRecord>();

  readonly busy = signal(false);
  readonly error = signal<string | null>(null);
  readonly done = signal<string | null>(null);
  comment = '';

  readonly licenceExpired = computed(() => this.ocr()?.expiryStatus === 'EXPIRED');
  readonly expiryUnresolved = computed(() => {
    const o = this.ocr();
    return !!o && (o.expiryStatus === 'UNRESOLVED' || (o.documentType === 'DRIVING_LICENSE' && !o.expiryStatus));
  });

  readonly canDecide = computed(() => this.reviewStatus() === 'PENDING' && this.sessionStatus() === 'MANUAL_REVIEW');
  readonly reviewLabel = computed(() => ({
    NOT_REQUIRED: 'NOT REQUIRED', PENDING: 'AWAITING DECISION', INFO_REQUESTED: 'INFO REQUESTED', APPROVED: 'APPROVED', REJECTED: 'REJECTED',
  })[this.reviewStatus()]);

  actionLabel(a: ReviewAction): string {
    return ACTION_LABEL[a];
  }

  async submit(action: ReviewAction): Promise<void> {
    this.error.set(null);
    this.done.set(null);
    if (this.comment.trim().length < 3) {
      this.error.set('Please enter a reviewer comment (at least 3 characters).');
      return;
    }
    if (action === 'APPROVE' && this.licenceExpired()) {
      this.error.set('An expired driving licence cannot be approved.');
      return;
    }
    if (action === 'APPROVE' && this.expiryUnresolved()) {
      this.error.set('The licence expiry date could not be established, so it cannot be approved.');
      return;
    }
    this.busy.set(true);
    try {
      const record = await firstValueFrom(this.api.act(this.sessionId(), { action, comment: this.comment.trim() }));
      this.comment = '';
      this.done.set(action === 'COMMENT' ? 'Comment recorded.' : `${ACTION_LABEL[action]}, recorded in the review history.`);
      this.changed.emit(record);
    } catch (e) {
      const err = e as ApiError;
      this.error.set(Object.values(err.fieldErrors ?? {})[0]?.[0] ?? err.message);
    } finally {
      this.busy.set(false);
    }
  }
}
