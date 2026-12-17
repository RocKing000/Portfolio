import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnDestroy, computed, effect, inject, input, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { AdminApiService } from '../../core/api/api.services';
import { ApiError, OcrField, OcrResult } from '../../core/models/api.models';
import { documentName } from '../../core/models/ocr-registry';
import { IconComponent } from '../../shared/components/icon.component';

const ACTION_TEXT: Record<string, { text: string; tone: string }> = {
  PROCEED: { text: 'Text read clearly', tone: 'success' },
  MANUAL_REVIEW: { text: 'Needs a reviewer', tone: 'warning' },
  RETRY: { text: 'Could not be read reliably', tone: 'danger' },
  REJECT: { text: 'Rejected: document expired', tone: 'danger' },
};

const EXPIRY_TEXT: Record<string, { text: string; tone: string }> = {
  VALID: { text: 'Licence valid', tone: 'success' },
  EXPIRED: { text: 'Licence EXPIRED', tone: 'danger' },
  UNRESOLVED: { text: 'Expiry not established', tone: 'warning' },
};

/** Validation states that mean "look at this field". */
const ATTENTION = new Set(['MISSING', 'UNCERTAIN', 'INVALID_FORMAT', 'CHECKSUM_FAILED', 'NOT_READ']);

export const UNMASK_REASON_MIN = 10;

/**
 * Extracted document information from OCR. Display only: values arrive already masked from the API (the primary
 * identification number has no `value`, only `maskedValue`). Administrators may reveal one non-Aadhaar identifier
 * with a recorded reason; the revealed value lives only in a signal, is never written to browser storage and is
 * hidden automatically after the server-provided expiry.
 */
@Component({
  selector: 'app-ocr-result',
  imports: [IconComponent, DecimalPipe, FormsModule],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @let o = ocr();
    <div class="ocr" data-testid="ocr-result">
      <h3>
        Extracted information
        <span class="label" data-testid="ocr-label">{{ o.verificationLabel }}</span>
        @if (o.isMock) { <span class="sim" data-testid="ocr-demo">demo OCR</span> }
      </h3>

      <div class="summary">
        <div>
          <span class="eyebrow">Document</span>
          <strong data-testid="ocr-doc-type">{{ docName() }}</strong>
          @if (o.documentType) { <span class="muted small">classified {{ o.classificationConfidence * 100 | number: '1.0-0' }}%</span> }
        </div>
        <span class="action" [attr.data-tone]="action().tone" data-testid="ocr-action">{{ action().text }}</span>
      </div>

      @if (expiry(); as e) {
        <div class="expiry" [attr.data-tone]="e.tone" data-testid="ocr-expiry" [attr.data-status]="o.expiryStatus">
          <strong>{{ e.text }}</strong>
          <span class="muted small">
            @switch (o.expiryStatus) {
              @case ('EXPIRED') { The validity date has passed. An expired licence cannot be approved. }
              @case ('UNRESOLVED') { The validity date could not be read with certainty ({{ o.expiryCode }}). A reviewer must read it from the image. }
              @default { Valid through the date shown{{ o.expiryCode === 'EXPIRES_TODAY' ? ' (expires today)' : '' }}. }
            }
            Checked on {{ o.expiryEvaluatedOn }} ({{ o.expiryTimeZone }}).
          </span>
        </div>
      }

      <table class="table fields">
        <tbody>
          @for (f of o.fields; track f.name) {
            <tr [class.attention]="needsAttention(f)" [attr.data-field]="f.name">
              <th scope="row">{{ f.label }}@if (f.mandatory ?? f.required) { <span class="req" title="Required">*</span> }</th>
              <td class="val">
                @if (f.isPrimaryIdentifier) {
                  @if (revealed(); as rv) {
                    <span class="mono revealed" data-testid="ocr-revealed">{{ rv.value }}</span>
                    <span class="countdown muted small">hides in {{ remaining() }} s</span>
                    <button type="button" class="btn btn-sm btn-ghost" (click)="hide()">Hide</button>
                  } @else {
                    <span class="mono masked" data-testid="ocr-masked-id"><app-icon name="lock" [size]="12" /> {{ f.maskedValue ?? '-' }}</span>
                  }
                } @else if (f.value) {
                  <span>{{ f.value }}</span>
                } @else {
                  <span class="muted">not read</span>
                }
                @if (needsAttention(f)) { <span class="flag" data-testid="ocr-flag" [title]="f.detailExplanation ?? ''">{{ flagText(f) }}</span> }
              </td>
              <td class="conf">
                @if (f.validationStatus !== 'MISSING' && f.validationStatus !== 'NOT_APPLICABLE') {
                  <span class="chip" [attr.data-band]="f.band" [title]="'OCR ' + pct(f.ocrConfidence) + ' · extraction ' + pct(f.extractionConfidence)">
                    {{ bandText(f.band) }} {{ minConf(f) * 100 | number: '1.0-0' }}%
                  </span>
                }
              </td>
            </tr>
          } @empty { <tr><td class="muted">No fields could be read.</td></tr> }
        </tbody>
      </table>

      @if (openChecks().length) {
        <ul class="guidance" data-testid="ocr-open-checks">
          @for (c of openChecks(); track c.rule) { <li><app-icon name="info" [size]="14" />{{ c.explanation }}</li> }
        </ul>
      }

      @if (o.guidance.length) {
        <ul class="guidance" data-testid="ocr-guidance">
          @for (g of o.guidance; track $index) { <li><app-icon name="info" [size]="14" />{{ g }}</li> }
        </ul>
      }

      @if (allowUnmask() && o.canUnmask && !revealed()) {
        @if (!dialogOpen()) {
          <button type="button" class="btn btn-sm unmask-btn" (click)="openDialog()" data-testid="unmask-open">
            <app-icon name="lock" [size]="13" /> Show full number (reason required)
          </button>
        } @else {
          <div class="unmask" role="dialog" aria-labelledby="unmask-title" data-testid="unmask-dialog">
            <strong id="unmask-title">Reveal the full {{ primary()?.label ?? 'number' }}</strong>
            <p class="muted small">Your name, the time and this reason are recorded in the audit log. The number is shown for a short time and is not saved in this browser.</p>
            <textarea class="input" rows="2" maxlength="256" [(ngModel)]="reason" name="unmaskReason" data-testid="unmask-reason"
                      placeholder="e.g. Comparing with the document image for review #123"></textarea>
            <div class="row">
              <span class="muted small">{{ reason.trim().length }}/{{ minReason }} characters minimum</span>
              <button type="button" class="btn btn-sm btn-ghost" (click)="closeDialog()">Cancel</button>
              <button type="button" class="btn btn-sm btn-primary" [disabled]="reason.trim().length < minReason || busy()"
                      (click)="unmask()" data-testid="unmask-confirm">Reveal</button>
            </div>
          </div>
        }
      }
      @if (unmaskError()) { <p class="err" role="alert" data-testid="unmask-error">{{ unmaskError() }}</p> }

      <p class="foot muted small">
        Read locally by {{ o.engine }} {{ o.engineVersion }} · catalogue {{ o.catalogueVersion }} · masking {{ o.maskingPolicyVersion }}.
        OCR reads printed text only; it does not check the document with its issuer.
      </p>
    </div>
  `,
  styles: `
    h3 { font-size: 13px; padding: 10px 18px 6px; display: flex; align-items: center; gap: 8px; flex-wrap: wrap; margin: 0; }
    .label { font-size: 10px; font-weight: 700; padding: 2px 6px; border-radius: 4px; background: var(--c-primary-50); color: var(--c-primary-600); }
    .sim { font-size: 9.5px; font-weight: 800; letter-spacing: .08em; text-transform: uppercase; padding: 2px 6px; border-radius: 4px; background: var(--c-warning-50); color: var(--c-warning); }
    .summary { display: flex; justify-content: space-between; align-items: center; gap: 10px; padding: 4px 18px 8px; }
    .summary > div { display: flex; flex-direction: column; }
    .eyebrow { font-size: 11px; color: var(--c-muted); font-weight: 600; text-transform: uppercase; letter-spacing: .05em; }
    .action { font-size: 11.5px; font-weight: 700; padding: 3px 8px; border-radius: 999px; background: var(--c-surface-2); }
    .action[data-tone='success'] { color: var(--c-success); }
    .action[data-tone='warning'] { color: var(--c-warning); background: var(--c-warning-50); }
    .action[data-tone='danger'] { color: var(--c-danger); background: var(--c-danger-50); }
    .expiry { margin: 0 18px 8px; padding: 6px 10px; border-radius: 8px; display: flex; gap: 8px; flex-wrap: wrap; align-items: baseline;
      background: var(--c-surface-2); font-size: 12.5px; }
    .expiry[data-tone='success'] strong { color: var(--c-success); }
    .expiry[data-tone='warning'] { background: var(--c-warning-50); } .expiry[data-tone='warning'] strong { color: var(--c-warning); }
    .expiry[data-tone='danger'] { background: var(--c-danger-50); } .expiry[data-tone='danger'] strong { color: var(--c-danger); }
    .table { margin: 0 2px; width: calc(100% - 4px); }
    .fields th { text-transform: none; letter-spacing: 0; font-size: 12px; font-weight: 600; background: none; width: 34%; color: var(--c-muted); border-bottom: 1px solid var(--c-border); }
    .fields td { font-weight: 600; }
    .req { color: var(--c-danger); margin-left: 2px; }
    tr.attention { background: var(--c-warning-50); }
    .val { display: flex; flex-wrap: wrap; gap: 6px; align-items: center; }
    .masked { display: inline-flex; gap: 4px; align-items: center; letter-spacing: .04em; }
    .revealed { color: var(--c-danger); }
    .flag { font-size: 10px; font-weight: 800; padding: 1px 5px; border-radius: 3px; background: #fff; color: var(--c-warning); border: 1px solid currentColor; }
    .conf { text-align: right; white-space: nowrap; }
    .chip { font-size: 10.5px; font-weight: 700; padding: 2px 6px; border-radius: 999px; background: var(--c-surface-2); color: var(--c-muted); }
    .chip[data-band='HIGH'] { color: var(--c-success); }
    .chip[data-band='MEDIUM'] { color: var(--c-warning); background: var(--c-warning-50); }
    .chip[data-band='LOW'] { color: var(--c-danger); background: var(--c-danger-50); }
    .guidance { list-style: none; margin: 8px 0 0; padding: 0 18px; display: flex; flex-direction: column; gap: 4px; font-size: 12.5px; color: var(--c-primary-600); }
    .guidance li { display: flex; gap: 6px; align-items: flex-start; }
    .guidance app-icon { margin-top: 3px; flex: none; }
    .unmask-btn { margin: 10px 18px 0; }
    .unmask { margin: 10px 18px 0; padding: 10px; border-radius: 8px; border: 1px solid var(--c-border); background: var(--c-surface-2); display: flex; flex-direction: column; gap: 6px; font-size: 12.5px; }
    .unmask p { margin: 0; }
    .unmask .row { display: flex; gap: 8px; align-items: center; justify-content: flex-end; }
    .unmask .row .muted { margin-right: auto; }
    .err { margin: 8px 18px 0; color: var(--c-danger); font-size: 12.5px; }
    .foot { margin: 10px 18px 0; }
    .small { font-size: 11.5px; }
  `,
})
export class OcrResultComponent implements OnDestroy {
  private readonly admin = inject(AdminApiService);

  readonly ocr = input.required<OcrResult>();
  readonly sessionId = input.required<string>();
  /** Show the reveal action (admin screens only; the server still enforces the Administrator role). */
  readonly allowUnmask = input(false);

  readonly minReason = UNMASK_REASON_MIN;
  readonly dialogOpen = signal(false);
  readonly busy = signal(false);
  readonly unmaskError = signal<string | null>(null);
  readonly revealed = signal<{ value: string; resultId: string } | null>(null);
  readonly remaining = signal(0);
  reason = '';
  private timer: ReturnType<typeof setInterval> | null = null;

  readonly primary = computed(() => this.ocr().fields.find((f) => f.isPrimaryIdentifier) ?? null);
  /** Checks over several details that the server did not pass. */
  readonly openChecks = computed(() => (this.ocr().detailChecks ?? []).filter((c) => c.outcome !== 'VALID' && c.outcome !== 'NOT_APPLICABLE'));
  readonly docName = computed(() => documentName(this.ocr().documentType));
  /** A mock engine's recommendation is never presented as a result. */
  readonly action = computed(() => this.ocr().isMock
    ? { text: 'Simulated, not verified', tone: 'warning' }
    : ACTION_TEXT[this.ocr().recommendedAction] ?? ACTION_TEXT['MANUAL_REVIEW']);
  readonly expiry = computed(() => {
    const s = this.ocr().expiryStatus;
    return s ? EXPIRY_TEXT[s] ?? EXPIRY_TEXT['UNRESOLVED'] : null;
  });

  constructor() {
    // A different result (reload, new attempt) must never show a value revealed for another one.
    effect(() => {
      const id = this.ocr().id;
      if (this.revealed() && this.revealed()!.resultId !== id) this.hide();
    });
  }

  needsAttention(f: OcrField): boolean {
    return ATTENTION.has(f.validationStatus) || (f.band === 'LOW' && f.validationStatus !== 'NOT_APPLICABLE') ||
      (f.required && f.band === 'MEDIUM') || this.blocksRequirement(f);
  }

  /** A mandatory detail the server did not accept. The server decides; this only shows it. */
  private blocksRequirement(f: OcrField): boolean {
    return !!f.mandatory && (f.detailOutcome === 'INVALID' || f.detailOutcome === 'MISSING' || f.detailOutcome === 'UNCERTAIN');
  }

  /** The reading's own problem is the more specific wording; otherwise the requirement outcome, never a softer one. */
  flagText(f: OcrField): string {
    if (this.blocksRequirement(f) && !ATTENTION.has(f.validationStatus)) {
      return f.detailOutcome === 'INVALID' ? 'NOT VALID' : f.detailOutcome === 'MISSING' ? 'NOT READ' : 'NEEDS CHECKING';
    }
    return this.statusText(f.validationStatus);
  }

  statusText(status: string): string {
    switch (status) {
      case 'MISSING': case 'NOT_READ': return 'NOT READ';
      case 'UNCERTAIN': return 'CHECK';
      case 'INVALID_FORMAT': return 'INVALID FORMAT';
      case 'CHECKSUM_FAILED': return 'CHECK DIGIT FAILED';
      default: return 'LOW CONFIDENCE';
    }
  }

  bandText(band: string): string {
    return band === 'HIGH' ? 'High' : band === 'MEDIUM' ? 'Medium' : 'Low';
  }

  minConf(f: OcrField): number {
    return Math.min(f.ocrConfidence, f.extractionConfidence);
  }

  pct(v: number): string {
    return `${Math.round(v * 100)}%`;
  }

  openDialog(): void {
    this.unmaskError.set(null);
    this.reason = '';
    this.dialogOpen.set(true);
  }

  closeDialog(): void {
    this.reason = '';
    this.dialogOpen.set(false);
  }

  async unmask(): Promise<void> {
    const field = this.primary();
    const reason = this.reason.trim();
    if (!field || reason.length < UNMASK_REASON_MIN) return;
    this.busy.set(true);
    this.unmaskError.set(null);
    try {
      const resultId = this.ocr().id;
      const r = await firstValueFrom(this.admin.unmaskIdentifier(this.sessionId(), resultId, { fieldName: field.name, reason }));
      this.closeDialog();
      this.revealed.set({ value: r.value, resultId });
      this.remaining.set(Math.max(1, r.expiresInSeconds));
      this.stopTimer();
      this.timer = setInterval(() => {
        const left = this.remaining() - 1;
        if (left <= 0) this.hide();
        else this.remaining.set(left);
      }, 1000);
    } catch (e) {
      const err = e as ApiError;
      this.unmaskError.set(err.status === 403 ? 'Only Administrators can reveal identification numbers.' : err.message);
    } finally {
      this.busy.set(false);
    }
  }

  hide(): void {
    this.stopTimer();
    this.revealed.set(null);
    this.remaining.set(0);
  }

  private stopTimer(): void {
    if (this.timer !== null) clearInterval(this.timer);
    this.timer = null;
  }

  ngOnDestroy(): void {
    this.hide();
  }
}
