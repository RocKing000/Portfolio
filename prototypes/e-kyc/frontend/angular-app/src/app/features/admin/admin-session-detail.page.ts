import { DatePipe, DecimalPipe, JsonPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnDestroy, OnInit, inject, input, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { AdminApiService, ReviewApiService } from '../../core/api/api.services';
import { AuthStore } from '../../core/auth/auth.store';
import { AdminSessionDetail, ApiError, CaseAssessments, Evidence, ReviewContext, SessionEvent } from '../../core/models/api.models';
import { IconComponent } from '../../shared/components/icon.component';
import { MetroNavigatorComponent } from '../../shared/components/metro-navigator.component';
import { StatusBadgeComponent } from '../../shared/components/status-badge.component';
import { ResultPanelComponent } from '../kyc/result-panel.component';
import { OcrDocumentsComponent } from './ocr-documents.component';
import { ReviewPanelComponent } from './review-panel.component';
import { BiometricReviewComponent } from './biometric-review.component';
import { AssessmentPanelComponent } from './assessment-panel.component';

@Component({
  selector: 'app-admin-session-detail-page',
  imports: [RouterLink, FormsModule, DatePipe, DecimalPipe, JsonPipe, MetroNavigatorComponent, StatusBadgeComponent, ResultPanelComponent, ReviewPanelComponent, OcrDocumentsComponent, IconComponent, BiometricReviewComponent, AssessmentPanelComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <a [routerLink]="auth.isApproverOnly() ? '/admin/reviews' : '/admin/sessions'" class="crumb">← {{ auth.isApproverOnly() ? 'Review queue' : 'Sessions' }}</a>
    @if (error()) { <div class="alert alert-danger">{{ error() }}</div> }
    @if (detail(); as d) {
      <header class="page-head">
        <div>
          <h1 class="mono">{{ d.state.reference }}</h1>
          <p class="muted">{{ d.state.id }} · created {{ d.state.createdAt | date: 'medium' }} · workflow v{{ d.state.workflowVersion }}</p>
        </div>
        <div class="badges">
          <app-status-badge [status]="d.state.status" /><app-status-badge [status]="d.state.outcome" />
          @if (d.state.reviewStatus === 'PENDING' || d.state.reviewStatus === 'INFO_REQUESTED') { <app-status-badge [status]="d.state.reviewStatus" [text]="'REVIEW ' + d.state.reviewStatus.replace('_', ' ')" /> }
        </div>
      </header>

      <section class="card nav">
        <app-metro-navigator [stations]="d.state.stations" [lineLabel]="'v' + d.state.workflowVersion" [compact]="true" />
        @if (d.state.statusMessage) { <p class="muted msg">{{ d.state.statusMessage }}</p> }
      </section>

      <div class="cols">
        <div class="stack">
          @if (d.state.reviewStatus !== 'NOT_REQUIRED' || d.reviewHistory.length) {
            <app-review-panel [sessionId]="d.state.id" [sessionStatus]="d.state.status" [reviewStatus]="d.state.reviewStatus"
                              [history]="d.reviewHistory" [ocr]="d.result.ocr ?? null" [context]="review()" [evidence]="d.evidence"
                              (changed)="load()" />
          }

          @if (assessments(); as a) {
            <app-assessment-panel [assessments]="a" [canRefresh]="auth.isAdministrator() && d.state.reviewStatus === 'PENDING'"
                                  (refresh)="refreshAssessments()" />
          }

          <app-ocr-documents [sessionId]="d.state.id" [version]="d" />

          <section class="card">
            <div class="card-header"><h2>Captured evidence</h2><span class="muted"><app-icon name="lock" [size]="13" /> encrypted at rest · every access is audited</span></div>
            <div class="retention" data-testid="retention" [attr.data-state]="d.rawImages?.state">
              @if (d.rawImages?.warning) {
                <span class="danger" role="alert" data-testid="raw-image-warning"><strong>Retention warning.</strong> {{ retentionWarning(d) }}</span>
              } @else {
                @switch (d.rawImages?.state) {
                  @case ('IN_USE') { <span class="muted">Images are held while the case is being processed.</span> }
                  @case ('RETAINED') { <span>Images are purged automatically after <strong>{{ d.retention.purgeAfter | date: 'mediumDate' }}</strong> ({{ d.retention.retentionDays }}-day retention).</span> }
                  @case ('PURGE_PENDING') { <span>Final decision made; image deletion is pending.</span> }
                  @case ('PURGED') { <span class="muted">Raw images were deleted after the final decision.</span> }
                  @default { <span class="muted">No images retained.</span> }
                }
              }
              @if (auth.isAdministrator() && d.retention.canDelete) {
                <button type="button" class="btn btn-sm btn-ghost danger" (click)="deleting.set(!deleting())" data-testid="delete-evidence-toggle">
                  <app-icon name="trash" [size]="14" /> Delete images…
                </button>
              }
            </div>
            @if (d.purge; as p) {
              <div class="retention" data-testid="purge-status" [attr.data-status]="p.status">
                @switch (p.status) {
                  @case ('COMPLETED') {
                    @if (d.rawImages?.state === 'INCONSISTENT') { <span>A deletion was recorded on {{ p.completedAt | date: 'medium' }}, but the case records contradict it.</span> }
                    @else { <span>Raw images, unmasked text and identifiers were deleted on <strong>{{ p.completedAt | date: 'medium' }}</strong> after the final decision.</span> }
                  }
                  @case ('INCOMPLETE') { <span class="danger"><strong>Deletion failed</strong> ({{ p.lastFailure }}). Attempt {{ p.attempts }}; next retry {{ p.nextAttemptAt | date: 'medium' }}.</span> }
                  @default { <span><strong>Deletion pending</strong> since {{ p.requiredAt | date: 'medium' }}.</span> }
                }
              </div>
            }
            @if (d.state.status === 'EXPIRED' && d.expiredPurge; as x) {
              <div class="retention" data-testid="expired-purge" [attr.data-status]="x.status">
                <span>
                  Expired {{ x.expiredAt | date: 'medium' }}.
                  @if (x.status === 'COMPLETED') { Images deleted {{ x.completedAt | date: 'medium' }}. }
                  @else if (x.holdReason) { <strong>Retention hold</strong> by {{ x.heldBy }}: {{ x.holdReason }}. Nothing is deleted while it stands. }
                  @else { Deletion due <strong>{{ x.scheduledFor | date: 'medium' }}</strong>. }
                  @if (x.status === 'INCOMPLETE') { <span class="danger"><strong>Retention exception</strong> ({{ x.lastFailure }}), {{ x.attempts }} attempt(s).</span> }
                  @if (x.filesMissing > 0) { <span class="danger">{{ x.filesMissing }} file(s) were missing and are not counted as deleted.</span> }
                </span>
                @if (auth.isAdministrator() && x.status !== 'COMPLETED') {
                  @if (x.holdReason) {
                    <button type="button" class="btn btn-sm btn-ghost" (click)="liftHold(d.state.id)" data-testid="lift-hold">Lift hold</button>
                  } @else {
                    <button type="button" class="btn btn-sm btn-ghost" (click)="placeHold(d.state.id)" data-testid="place-hold">Place retention hold…</button>
                  }
                }
              </div>
            }
            @if (deleting()) {
              <div class="delete-box" data-testid="delete-evidence">
                <label>Reason for deletion (recorded in the audit log)
                  <input class="input" [(ngModel)]="deleteReason" name="deleteReason" maxlength="256" data-testid="delete-reason"
                         placeholder="e.g. Data subject erasure request #123" />
                </label>
                <button type="button" class="btn btn-sm btn-danger" (click)="deleteAll(d.state.id)" [disabled]="deleteReason.trim().length < 5"
                        data-testid="delete-evidence-confirm">Permanently delete all images</button>
              </div>
            }
            <div class="evidence">
              @for (e of d.evidence; track e.id) {
                <figure [class.superseded]="!e.isCurrent" [class.deleted]="e.deletedAt">
                  @if (e.deletedAt) {
                    <div class="gone" data-testid="evidence-deleted"><app-icon name="trash" [size]="20" /><span>Deleted {{ e.deletedAt | date: 'medium' }}</span>
                      <span class="muted">by {{ e.deletedBy }}, {{ e.deletionReason }}</span></div>
                  } @else if (images()[e.id]; as url) { <img [src]="url" [alt]="e.evidenceType" /> }
                  @else { <button type="button" class="btn btn-sm" (click)="loadImage(d.state.id, e)">View image</button> }
                  <figcaption>
                    <strong>{{ e.evidenceType }}</strong> · attempt {{ e.attempt }} @if (!e.isCurrent) { · superseded }
                    <span class="muted">{{ e.sizeBytes / 1024 | number: '1.0-0' }} KB · {{ e.capturedAt | date: 'mediumTime' }}</span>
                  </figcaption>
                </figure>
              } @empty { <p class="muted pad">No images captured.</p> }
            </div>
            @if (d.evidenceAccessLog.length) {
              <details class="access" data-testid="evidence-access-log">
                <summary>Evidence access history ({{ d.evidenceAccessLog.length }})</summary>
                <ul>
                  @for (a of d.evidenceAccessLog; track a.id) {
                    <li><span class="mono">{{ a.timestamp | date: 'medium' }}</span> <code>{{ a.action }}</code> {{ a.userName }}</li>
                  }
                </ul>
              </details>
            }
          </section>

          @if (d.biometrics; as bio) { <app-biometric-review [biometrics]="bio" /> }

          <section class="card">
            <div class="card-header"><h2>Verification checks</h2><span class="muted">all attempts</span></div>
            <div class="table-wrap"><table class="table">
              <thead><tr><th>Check</th><th>Station</th><th>Attempt</th><th>Status</th><th>Score</th><th>Summary</th></tr></thead>
              <tbody>
                @for (c of d.allChecks; track $index) {
                  <tr>
                    <td>{{ c.checkType }} @if (c.isMock) { <span class="mock">SIMULATED</span> }</td>
                    <td class="small">{{ c.station.replace('_', ' ') }}</td>
                    <td>{{ c.attempt }}</td>
                    <td><app-status-badge [status]="c.isMock ? 'SIMULATED' : c.status" /></td>
                    <td>{{ c.score !== null ? (c.score | number: '1.2-3') : '-' }}@if (c.threshold !== null) { <span class="muted"> / {{ c.threshold | number: '1.2-2' }}</span> }</td>
                    <td class="small">{{ c.summary }}</td>
                  </tr>
                } @empty { <tr><td colspan="6" class="muted">No checks executed.</td></tr> }
              </tbody>
            </table></div>
          </section>

          <section class="card">
            <div class="card-header"><h2>Event timeline</h2><span class="muted">{{ d.events.length }} events</span></div>
            <ol class="timeline">
              @for (e of d.events; track e.id) {
                <li [attr.data-kind]="kind(e.eventType)">
                  <span class="time mono">{{ e.occurredAt | date: 'HH:mm:ss.SSS' }}</span>
                  <div>
                    <code>{{ e.eventType }}</code> @if (e.station) { <span class="muted small">· {{ e.station }}</span> }
                    <div class="small">{{ e.message }}</div>
                    @if (blockerCodes(e); as codes) {
                      <ul class="blocked" data-testid="timeline-blockers">
                        @for (code of codes; track code) { <li>{{ explain(code) }} <code>{{ code }}</code></li> }
                      </ul>
                    } @else if (e.data) { <pre>{{ e.data | json }}</pre> }
                  </div>
                </li>
              }
            </ol>
          </section>
        </div>
        <app-result-panel [result]="d.result" [allowUnmask]="true" />
      </div>
    } @else if (!error()) { <p class="muted">Loading…</p> }
  `,
  styles: `
    .crumb { display: inline-block; margin-bottom: 10px; font-size: 13px; }
    .page-head { display: flex; justify-content: space-between; align-items: flex-end; margin-bottom: 14px; }
    h1 { font-size: 22px; } p { margin: 4px 0 0; }
    .badges { display: flex; gap: 6px; }
    .nav { padding: 14px 16px 8px; margin-bottom: 16px; }
    .msg { font-size: 12.5px; margin: 6px 0 0; }
    .cols { display: grid; grid-template-columns: minmax(0, 1fr) 400px; gap: 16px; align-items: start; }
    .stack { display: flex; flex-direction: column; gap: 16px; }
    .evidence { display: grid; grid-template-columns: repeat(auto-fill, minmax(190px, 1fr)); gap: 12px; padding: 14px; }
    figure { margin: 0; border: 1px solid var(--c-border); border-radius: 8px; overflow: hidden; display: flex; flex-direction: column; min-height: 150px; }
    figure > .btn { margin: auto; }
    figure img { width: 100%; aspect-ratio: 4/3; object-fit: cover; background: #000; }
    figure.superseded { opacity: .6; }
    figcaption { padding: 8px 10px; font-size: 12px; display: flex; flex-direction: column; border-top: 1px solid var(--c-border); }
    .pad { padding: 0 4px; }
    .small { font-size: 12px; }
    .retention { display: flex; align-items: center; justify-content: space-between; gap: 10px; padding: 10px 14px 0; font-size: 12.5px; }
    .danger { color: var(--c-danger); }
    .btn-danger { background: var(--c-danger); border-color: var(--c-danger); color: #fff; }
    .delete-box { margin: 10px 14px 0; padding: 10px; border-radius: 8px; background: var(--c-danger-50); display: flex; gap: 10px; align-items: flex-end; flex-wrap: wrap; font-size: 12.5px; font-weight: 600; }
    .delete-box label { display: flex; flex-direction: column; gap: 4px; flex: 1; min-width: 240px; }
    figure.deleted { opacity: .75; }
    .gone { margin: auto; padding: 12px; display: flex; flex-direction: column; align-items: center; gap: 4px; text-align: center; font-size: 12px; color: var(--c-danger); }
    .access { padding: 0 14px 12px; font-size: 12px; }
    .access summary { cursor: pointer; font-weight: 600; }
    .access ul { margin: 6px 0 0; padding-left: 16px; }
    .table-wrap { overflow-x: auto; }
    .table-wrap td.small { min-width: 120px; }
    .mock { font-size: 9px; font-weight: 800; padding: 1px 5px; border-radius: 3px; background: var(--c-warning-50); color: var(--c-warning); margin-left: 4px; }
    .timeline { list-style: none; margin: 0; padding: 8px 16px 14px; max-height: 520px; overflow: auto; }
    .timeline li { display: grid; grid-template-columns: 100px 1fr; gap: 12px; padding: 8px 0 8px 12px; border-left: 2px solid var(--c-border); position: relative; }
    .timeline li::before { content: ''; position: absolute; left: -6px; top: 13px; width: 10px; height: 10px; border-radius: 50%; background: var(--c-pending); border: 2px solid #fff; }
    .timeline li[data-kind='good']::before { background: var(--c-success); }
    .timeline li[data-kind='warn']::before { background: var(--c-warning); }
    .timeline li[data-kind='bad']::before { background: var(--c-danger); }
    .timeline li[data-kind='info']::before { background: var(--c-primary); }
    .time { font-size: 11.5px; color: var(--c-muted); padding-top: 2px; }
    code { font-size: 12px; color: var(--c-primary-600); }
    .timeline .blocked { margin: 4px 0 0; padding-left: 16px; font-size: 12px; }
    .timeline .blocked li { display: list-item; border: 0; padding: 0; }
    .timeline .blocked li::before { content: none; }
    pre { margin: 4px 0 0; padding: 6px 8px; font-size: 11px; background: var(--c-surface-2); border-radius: 6px; white-space: pre-wrap; }
    @media (max-width: 1280px) { .cols { grid-template-columns: 1fr; } }
  `,
})
export class AdminSessionDetailPage implements OnInit, OnDestroy {
  private readonly api = inject(AdminApiService);
  private readonly reviewApi = inject(ReviewApiService);
  readonly review = signal<ReviewContext | null>(null);
  readonly assessments = signal<CaseAssessments | null>(null);
  readonly id = input.required<string>();
  readonly detail = signal<AdminSessionDetail | null>(null);
  readonly error = signal<string | null>(null);
  readonly images = signal<Record<string, string>>({});
  readonly deleting = signal(false);
  readonly auth = inject(AuthStore);
  deleteReason = '';

  ngOnInit(): Promise<void> {
    return this.load();
  }

  async load(): Promise<void> {
    try {
      const detail = await firstValueFrom(this.api.session(this.id()));
      // A stale context must never offer a decision on a case that has since changed.
      this.review.set(null);
      this.assessments.set(null);
      this.detail.set(detail);
      if (detail.state.reviewStatus !== 'NOT_REQUIRED' || detail.reviewHistory.length) {
        this.review.set(await firstValueFrom(this.reviewApi.context(this.id())));
      }
      this.assessments.set(await firstValueFrom(this.reviewApi.assessments(this.id())));
    } catch (e) {
      this.error.set((e as ApiError).message);
    }
  }

  async refreshAssessments(): Promise<void> {
    try {
      await firstValueFrom(this.reviewApi.refreshAssessments(this.id()));
      await this.load();
    } catch (e) {
      this.error.set((e as ApiError).message);
    }
  }

  /** Approval-gate blocker codes of a timeline entry; null when the entry carries something else. */
  blockerCodes(e: SessionEvent): string[] | null {
    const codes = e.data?.['approvalBlockers'];
    return Array.isArray(codes) ? (codes as string[]) : null;
  }

  explain(code: string): string {
    return this.review()?.glossary[code] ?? 'A mandatory check has not passed.';
  }

  async deleteAll(sessionId: string): Promise<void> {
    if (!confirm('Permanently delete all images of this session? This cannot be undone.')) return;
    try {
      await firstValueFrom(this.api.deleteEvidence(sessionId, this.deleteReason.trim()));
      Object.values(this.images()).forEach((u) => URL.revokeObjectURL(u));
      this.images.set({});
      this.deleting.set(false);
      this.deleteReason = '';
      await this.load();
    } catch (e) {
      this.error.set((e as ApiError).message);
    }
  }

  async placeHold(sessionId: string): Promise<void> {
    const reason = prompt('Reason for the retention hold (recorded in the audit log):')?.trim();
    if (!reason) return;
    await this.holdCommand(() => this.api.placeRetentionHold(sessionId, reason));
  }

  async liftHold(sessionId: string): Promise<void> {
    if (!confirm('Lift the retention hold? The images become eligible for deletion.')) return;
    await this.holdCommand(() => this.api.liftRetentionHold(sessionId));
  }

  private async holdCommand(command: () => ReturnType<AdminApiService['liftRetentionHold']>): Promise<void> {
    try {
      await firstValueFrom(command());
      await this.load();
    } catch (e) {
      this.error.set((e as ApiError).message);
    }
  }

  /** Why the server raised the retention warning. Codes and counts only, never case data. */
  retentionWarning(d: AdminSessionDetail): string {
    const n = d.rawImages?.liveImages ?? 0;
    switch (d.rawImages?.state) {
      case 'PURGE_FAILED': return d.expiredPurge
        ? `Deletion of this expired session's images is incomplete; ${n} image record(s) remain. See the details below.`
        : 'The deletion that follows the final decision failed. It is retried automatically; see the details below and the audit log.';
      case 'PURGE_OVERDUE': return 'The deletion that follows the final decision has not run in good time. Check that the purge worker is running.';
      case 'RETENTION_OVERDUE': return `${n} image(s) are still stored after the retention period ended.`;
      case 'RETENTION_UNRESOLVED': return `This case finished while still waiting for the applicant, so no rule is deleting its ${n} image(s). An administrator must decide.`;
      default: return `The case, its deletion record and its ${n} stored image(s) do not agree. Investigate before treating anything as deleted.`;
    }
  }

  async loadImage(sessionId: string, e: Evidence): Promise<void> {
    try {
      const blob = await firstValueFrom(this.api.evidence(sessionId, e.id));
      this.images.update((m) => ({ ...m, [e.id]: URL.createObjectURL(blob) }));
    } catch (err) {
      this.error.set((err as ApiError).message);
    }
  }

  kind(type: string): string {
    if (/COMPLETED$|VALIDATED|CAPTURED|STARTED$|INITIALIZED/.test(type) && !type.startsWith('KYC_F')) return type === 'KYC_COMPLETED' ? 'good' : 'info';
    if (type === 'REVIEW_APPROVED') return 'good';
    if (/MANUAL_REVIEW|RETRY|TIMEOUT|SKIPPED|INFO_REQUESTED|REOPENED|REVIEW_COMMENTED/.test(type)) return 'warn';
    if (/FAILED|ERROR|CANCELLED|EXPIRED|REJECTED|DELETED/.test(type)) return 'bad';
    return 'neutral';
  }

  ngOnDestroy(): void {
    Object.values(this.images()).forEach((u) => URL.revokeObjectURL(u));
  }
}
