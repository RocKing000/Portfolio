import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { ReviewApiService } from '../../core/api/api.services';
import { AuthStore } from '../../core/auth/auth.store';
import { ApiError, Evidence, OcrResult, ReviewAction, ReviewActionRequest, ReviewContext, ReviewRecord, ReviewStatus, SessionStatus } from '../../core/models/api.models';
import { REASON_CATEGORY_VALUES, ReasonCategory } from '../../core/models/programme-contracts';
import { IconComponent } from '../../shared/components/icon.component';
import { StatusBadgeComponent } from '../../shared/components/status-badge.component';

const ACTION_LABEL: Record<ReviewAction, string> = {
  COMMENT: 'Comment',
  APPROVE: 'Approved',
  REJECT: 'Rejected',
  REQUEST_INFO: 'Requested information',
  RECOMMEND_APPROVAL: 'Recommended approval',
  RECOMMEND_REJECTION: 'Recommended rejection',
  REQUEST_EXCEPTION: 'Requested exceptional approval',
  APPROVE_EXCEPTION: 'Approved by exception (second approval)',
  REFUSE_EXCEPTION: 'Refused exceptional approval',
  CANCEL_EXCEPTION: 'Withdrew the exception request',
};

const reasonText = (c: ReasonCategory): string => c.charAt(0) + c.slice(1).toLowerCase().replaceAll('_', ' ');

/**
 * Staff workspace on the session detail page. Operators comment and recommend; reviewers decide, and approving over checks
 * that did not pass needs a second, independent approver. The server enforces every rule; without its context no decision is offered.
 * Extracted values cannot be edited.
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
          <p class="lead">Inspect the evidence, extracted data and checks, then decide.</p>
        } @else if (secondApprover()) {
          <p class="lead" data-testid="review-second-approver">You are asked for an independent second approval. Examine the images yourself, then approve or refuse the request.</p>
        } @else if (recommendOnly()) {
          <p class="lead" data-testid="review-recommend-only">You can examine, comment and recommend. A reviewer (administrator) decides.</p>
        } @else if (awaiting() && !context()) {
          <p class="lead" role="alert" data-testid="review-no-context">The approval checks could not be loaded, so no decision is offered. Reload the page.</p>
        } @else if (reviewStatus() === 'INFO_REQUESTED') {
          <p class="lead">Waiting for the applicant to provide the requested information. The session returns to the queue afterwards.</p>
        }

        @if (awaiting() && context(); as c) {
          @if (c.approvalUnavailable) {
            <div class="alert alert-danger" role="alert" data-testid="review-originals-gone">{{ c.approvalUnavailable }}</div>
          }
          @if (c.blockers.length) {
            <div class="blockers" data-testid="review-blockers">
              <strong>Not passed.</strong>
              <ul>
                @for (b of c.blockers; track b.id) {
                  <li>
                    @if (canDecide() && !c.pendingException && !exceptionBarred()) {
                      <input type="checkbox" [checked]="excepted().has(b.id)" (change)="toggleException(b.id)" [attr.data-except]="b.id"
                             [attr.aria-label]="'Ask an exception for ' + (b.detail ?? b.code)" />
                    }
                    <app-status-badge [status]="b.outcome" /> {{ b.explanation }} <code>{{ b.code }}</code>
                    @if (b.detail) { <span class="small" data-testid="review-blocker-detail">{{ b.detail }}</span> }
                    @if (b.exceptionPermitted !== true) { <strong data-testid="review-no-exception">Takes no exception.</strong> }</li>
                }
              </ul>
              @if (exceptionBarred()) {
                <p class="small" role="alert" data-testid="review-exception-barred">An authenticity, biometric or unclassified check has not passed, so no exception can be asked for or approved. It remains unresolved.</p>
              } @else if (canDecide() && !c.pendingException) {
                <p class="small">Tick each check you ask an exception for. Any check left unticked keeps the case blocked.</p>
              }
            </div>
          }
          @if (c.pendingException; as p) {
            <div class="alert alert-warning pending" data-testid="review-pending-exception">
              <strong>Awaiting second approval.</strong> {{ p.requestedBy }} requested an exceptional approval
              on {{ p.requestedAt | date: 'medium' }}@if (p.reasonCategory) { ({{ reasonText(p.reasonCategory) }}) }.
              <p class="comment">{{ p.explanation }}</p>
              <p class="small">Images cited: {{ cited(p.evidenceRefs) }}</p>
              @if (p.requestedByYou) {
                <p class="small" data-testid="review-own-request">You cannot approve or refuse your own request. An independent approver must.</p>
              } @else if (!c.canSecondApprove && c.secondApprovalBlockedReason) {
                <p class="small" data-testid="review-not-eligible">{{ c.secondApprovalBlockedReason }}</p>
              }
              @if (c.eligibleApproverExists === false) {
                <p class="small" role="alert" data-testid="review-no-approver">No account can currently give this second approval. The case stays pending until one can.</p>
              }
            </div>
          }
          @if (canDecide()) {
            <label class="field">
              <span>Reason category <em>(required to reject or to request an exception)</em></span>
              <select class="input" [(ngModel)]="reasonCategory" name="reasonCategory" data-testid="review-reason">
                <option value="">Choose…</option>
                @for (r of reasons; track r) { <option [value]="r">{{ reasonText(r) }}</option> }
              </select>
            </label>
          }
          <fieldset class="field" data-testid="review-evidence">
            <legend>Images you examined <em>(required to approve)</em></legend>
            @for (e of citable(); track e.id) {
              <label class="check">
                <input type="checkbox" [checked]="selected().has(e.id)" (change)="toggle(e.id)" [attr.data-evidence]="e.id" />
                {{ evidenceLabel(e) }}
              </label>
            } @empty { <span class="muted">No current image of this case exists, so it cannot be approved.</span> }
          </fieldset>
        }

        @if (context()?.exception; as x) {
          <div class="exception" data-testid="review-exception" [attr.data-state]="x.state">
            <strong>Exception {{ x.state.toLowerCase() }}.</strong>
            An exception does not pass a check or verify anything with an issuer. It was asked for these, as they stood:
            <ul>
              @for (b of x.blockers; track b.id) {
                <li><app-status-badge [status]="b.outcome" /> {{ b.explanation }} <code>{{ b.code }}</code></li>
              }
            </ul>
          </div>
        }

        <label class="field">
          <span>Comment or explanation <em>(internal, required; say what you examined and why. No identification numbers.)</em></span>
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
          @if (secondApprover()) {
            <button type="button" class="btn btn-success" (click)="submit('APPROVE_EXCEPTION')" [disabled]="busy() || approvalImpossible()" data-testid="review-approve-exception">
              <app-icon name="check" [size]="16" /> Approve the exception
            </button>
            <button type="button" class="btn btn-ghost" (click)="submit('REFUSE_EXCEPTION')" [disabled]="busy()" data-testid="review-refuse-exception">Refuse the exception</button>
          }
          @if (canDecide()) {
            @if (context()!.pendingException; as p) {
              @if (p.requestedByYou) {
                <button type="button" class="btn btn-ghost" (click)="submit('CANCEL_EXCEPTION')" [disabled]="busy()" data-testid="review-cancel-exception">Withdraw my request</button>
              }
            } @else {
              <button type="button" class="btn btn-success" (click)="submit(approveAction())" [disabled]="busy() || approvalImpossible()"
                      [title]="licenceExpired() ? 'An expired driving licence cannot be approved' : expiryUnresolved() ? 'The licence expiry is not established' : ''" data-testid="review-approve">
                <app-icon name="check" [size]="16" /> {{ context()!.exceptionRequired ? 'Request exceptional approval' : 'Approve' }}
              </button>
            }
            <button type="button" class="btn btn-danger" (click)="submit('REJECT')" [disabled]="busy()" data-testid="review-reject">
              <app-icon name="x" [size]="16" /> Reject
            </button>
          } @else if (recommendOnly()) {
            <button type="button" class="btn" (click)="submit('RECOMMEND_APPROVAL')" [disabled]="busy()" data-testid="review-recommend-approval">Recommend approval</button>
            <button type="button" class="btn" (click)="submit('RECOMMEND_REJECTION')" [disabled]="busy()" data-testid="review-recommend-rejection">Recommend rejection</button>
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
    .pending { display: block; }
    .history { border-top: 1px solid var(--c-border); padding: 10px 16px 14px; }
    .history h3 { font-size: 13px; margin: 0 0 8px; }
    ol { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 8px; }
    li { padding: 8px 10px; border-radius: 8px; background: var(--c-surface-2); border-left: 3px solid var(--c-pending); font-size: 12.5px; }
    li[data-action='APPROVE'], li[data-action='APPROVE_EXCEPTION'] { border-left-color: var(--c-success); }
    li[data-action='REJECT'] { border-left-color: var(--c-danger); }
    li[data-action='REQUEST_INFO'] { border-left-color: var(--c-warning); }
    .comment { margin: 4px 0 0; white-space: pre-wrap; }
    .blockers, .exception { font-size: 12.5px; }
    .exception ul { list-style: none; margin: 6px 0 0; padding: 0; }
    .blockers ul { list-style: none; margin: 6px 0 0; padding: 0; }
    .blockers li { border-left-color: var(--c-warning); margin-bottom: 4px; }
    .blockers code { font-size: 11px; color: var(--c-muted); }
    fieldset.field { border: 1px solid var(--c-border); border-radius: 8px; margin: 0; }
    .check { font-weight: 400; display: flex; gap: 6px; align-items: center; }
    .to-applicant { margin: 4px 0 0; }
    .small { font-size: 11.5px; margin: 4px 0 0; }
  `,
})
export class ReviewPanelComponent {
  private readonly api = inject(ReviewApiService);
  private readonly auth = inject(AuthStore);

  readonly sessionId = input.required<string>();
  readonly sessionStatus = input.required<SessionStatus>();
  readonly reviewStatus = input.required<ReviewStatus>();
  readonly history = input.required<ReviewRecord[]>();
  /** Current OCR result of the session (expiry status of a driving licence, rule R1). */
  readonly ocr = input<OcrResult | null>(null);
  /** The server's decision context; null while unknown, which offers no decision. */
  readonly context = input<ReviewContext | null>(null);
  readonly evidence = input<Evidence[]>([]);
  /** Emitted after every successful action so the page reloads the session. */
  readonly changed = output<ReviewRecord>();

  readonly busy = signal(false);
  readonly error = signal<string | null>(null);
  readonly done = signal<string | null>(null);
  comment = '';
  reasonCategory: ReasonCategory | '' = '';
  readonly reasons = REASON_CATEGORY_VALUES;
  readonly reasonText = reasonText;
  readonly selected = signal<ReadonlySet<string>>(new Set<string>());
  readonly excepted = signal<ReadonlySet<string>>(new Set<string>());
  readonly citable = computed(() => this.evidence().filter((e) => e.isCurrent && !e.deletedAt));

  readonly licenceExpired = computed(() => this.ocr()?.expiryStatus === 'EXPIRED');
  readonly expiryUnresolved = computed(() => {
    const o = this.ocr();
    return !!o && (o.expiryStatus === 'UNRESOLVED' || (o.documentType === 'DRIVING_LICENSE' && !o.expiryStatus));
  });

  readonly awaiting = computed(() => this.reviewStatus() === 'PENDING' && this.sessionStatus() === 'MANUAL_REVIEW');
  readonly canDecide = computed(() => this.awaiting() && this.context()?.canDecide === true);
  readonly secondApprover = computed(
    () => this.awaiting() && !!this.context()?.pendingException && this.context()?.canSecondApprove === true,
  );
  readonly recommendOnly = computed(
    () => this.awaiting() && this.context()?.canDecide === false && !this.auth.isApproverOnly(),
  );
  readonly approveAction = computed<ReviewAction>(() => (this.context()?.exceptionRequired === false ? 'APPROVE' : 'REQUEST_EXCEPTION'));
  /** One blocker the server does not allow to be excepted bars the exception as a whole. */
  readonly exceptionBarred = computed(() => (this.context()?.blockers ?? []).some((b) => b.exceptionPermitted !== true));
  readonly approvalImpossible = computed(
    () => this.licenceExpired() || this.expiryUnresolved() || !!this.context()?.approvalUnavailable || this.exceptionBarred(),
  );
  readonly reviewLabel = computed(() => ({
    NOT_REQUIRED: 'NOT REQUIRED', PENDING: 'AWAITING DECISION', INFO_REQUESTED: 'INFO REQUESTED', APPROVED: 'APPROVED', REJECTED: 'REJECTED',
  })[this.reviewStatus()]);

  actionLabel(a: ReviewAction): string {
    return ACTION_LABEL[a];
  }

  toggle(id: string): void {
    this.selected.update((s) => {
      const next = new Set(s);
      if (!next.delete(id)) next.add(id);
      return next;
    });
  }

  toggleException(id: string): void {
    this.excepted.update((s) => {
      const next = new Set(s);
      if (!next.delete(id)) next.add(id);
      return next;
    });
  }

  evidenceLabel(e: Evidence): string {
    return `${e.evidenceType.replaceAll('_', ' ').toLowerCase()} (attempt ${e.attempt})`;
  }

  cited(ids: string[]): string {
    const known = this.evidence().filter((e) => ids.includes(e.id)).map((e) => this.evidenceLabel(e));
    return known.join(', ') || `${ids.length} image(s)`;
  }

  async submit(action: ReviewAction): Promise<void> {
    this.error.set(null);
    this.done.set(null);
    if (this.comment.trim().length < 3) {
      this.error.set('Please enter a reviewer comment (at least 3 characters).');
      return;
    }
    const approves = action === 'APPROVE' || action === 'APPROVE_EXCEPTION' || action === 'REQUEST_EXCEPTION';
    if (approves && this.licenceExpired()) {
      this.error.set('An expired driving licence cannot be approved.');
      return;
    }
    if (approves && this.expiryUnresolved()) {
      this.error.set('The licence expiry date could not be established, so it cannot be approved.');
      return;
    }
    if ((action === 'REJECT' || action === 'REQUEST_EXCEPTION') && !this.reasonCategory) {
      this.error.set('Choose a reason category.');
      return;
    }
    const evidenceRefs = this.citable().map((e) => e.id).filter((id) => this.selected().has(id));
    if (approves && !evidenceRefs.length) {
      this.error.set('Select the images you examined.');
      return;
    }
    // Only what is still listed counts; the server refuses a request that leaves a blocker out.
    const blockers = this.context()?.blockers ?? [];
    const exceptedBlockers = blockers.map((b) => b.id).filter((id) => this.excepted().has(id));
    if (action === 'REQUEST_EXCEPTION' && exceptedBlockers.length < blockers.length) {
      this.error.set('Tick every check the exception is for. Unticked checks would keep the case blocked.');
      return;
    }
    const request: ReviewActionRequest = { action, comment: this.comment.trim() };
    if (action === 'REQUEST_EXCEPTION') request.exceptedBlockers = exceptedBlockers;
    if (this.reasonCategory && action !== 'COMMENT') request.reasonCategory = this.reasonCategory;
    if (evidenceRefs.length) request.evidenceRefs = evidenceRefs;
    this.busy.set(true);
    try {
      const record = await firstValueFrom(this.api.act(this.sessionId(), request));
      this.comment = '';
      this.reasonCategory = '';
      this.selected.set(new Set<string>());
      this.excepted.set(new Set<string>());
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
