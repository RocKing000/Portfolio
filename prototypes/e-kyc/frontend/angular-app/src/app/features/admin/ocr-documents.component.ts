import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnDestroy, effect, inject, input, signal, untracked } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { AdminApiService } from '../../core/api/api.services';
import { ApiError, OcrField, OcrResult, OcrText } from '../../core/models/api.models';
import { documentName, pageLabel } from '../../core/models/ocr-registry';
import { IconComponent } from '../../shared/components/icon.component';

const RECONCILIATION: Record<string, string> = {
  AGREEMENT: 'printed zone and MRZ agree',
  SINGLE_SOURCE_VIZ: 'printed zone only',
  SINGLE_SOURCE_MRZ: 'MRZ only',
  CONFLICT: 'printed zone and MRZ differ',
  UNRESOLVED: 'printed zone and MRZ cannot be compared',
  UNAVAILABLE: 'neither source usable',
};

const MIN_REASON = 10;

/**
 * Reviewer's read-only view of every current analysis of a session: field statuses, where each value came from, the
 * separate passport readings and the recognised text. There is deliberately nothing to edit here. Text is fetched on
 * demand, held only in memory, and the unmasked form (Administrator, with a reason) hides itself again.
 */
@Component({
  selector: 'app-ocr-documents',
  imports: [DatePipe, FormsModule, IconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (results().length) {
      <section class="card" data-testid="ocr-documents">
        <div class="card-header">
          <h2>Documents read by OCR</h2>
          <span class="muted">read-only · readings are not verified and cannot be edited</span>
        </div>
        @for (r of results(); track r.id) {
          <article [attr.data-testid]="'ocr-document-' + r.documentType">
            <h3>{{ name(r) }} @if (r.requirementKey) { <span class="muted small">· {{ r.requirementKey }}</span> }</h3>
            @if (r.reviewReasons.length) { <p class="small reasons" data-testid="ocr-review-reasons">For review: {{ r.reviewReasons.join(', ') }}</p> }
            @if (r.fieldNotes?.length) { <p class="small muted" data-testid="ocr-field-notes">Optional fields noted, not blocking: {{ r.fieldNotes!.join(', ') }}</p> }

            <table class="table">
              <thead><tr><th>Field</th><th>Value</th><th>Status</th><th>Requirement check</th><th>Source</th></tr></thead>
              <tbody>
                @for (f of r.fields; track f.name) {
                  <tr [attr.data-field]="f.name" [attr.data-status]="f.status">
                    <th scope="row">{{ f.label }}@if (f.mandatory ?? f.required) { <span class="req" title="Mandatory">*</span> }</th>
                    <td>
                      {{ shown(f) }}
                      @if (f.candidates?.length && f.reconciliation) {
                        <ul class="candidates">
                          @for (c of f.candidates; track c.source) { <li><strong>{{ c.source }}</strong> {{ c.value ?? '-' }} <span class="muted">({{ c.status.toLowerCase() }})</span></li> }
                        </ul>
                      }
                    </td>
                    <td><span class="status" [attr.data-status]="f.status">{{ f.status ?? f.validationStatus }}</span></td>
                    <td class="small" data-testid="ocr-detail">
                      @if (f.detailOutcome) {
                        <span class="outcome" [attr.data-outcome]="f.detailOutcome">{{ f.detailOutcome }}</span>
                        <span class="muted">· {{ f.mandatory ? 'mandatory' : 'optional' }}</span>
                        <div>{{ f.detailExplanation }} <span class="muted">({{ f.detailReason }})</span></div>
                      } @else {
                        <span class="muted">not evaluated</span>
                      }
                    </td>
                    <td class="small muted">{{ provenance(f) }}</td>
                  </tr>
                }
              </tbody>
            </table>

            @if (r.detailChecks?.length) {
              <ul class="checks small" data-testid="ocr-detail-checks">
                @for (c of r.detailChecks; track c.rule) {
                  <li><span class="outcome" [attr.data-outcome]="c.outcome">{{ c.outcome }}</span> {{ c.rule }} ({{ c.fields.join(', ') }}): {{ c.explanation }} <span class="muted">({{ c.reason }})</span></li>
                }
              </ul>
            }
            @if (r.detailRuleset) { <p class="small muted">Detail rules {{ r.detailRuleset }}. A detail check does not establish that the document is genuine.</p> }

            @if (r.hasText) {
              <div class="text">
                <button type="button" class="btn btn-sm" (click)="show(r)" [disabled]="busy()" data-testid="ocr-text-show">Show recognised text (masked)</button>
                @if (r.canUnmaskText) {
                  <input class="input" maxlength="256" [(ngModel)]="reason" [name]="'reason-' + r.id" placeholder="Reason for showing unmasked text (10+ characters)" data-testid="ocr-text-reason" />
                  <button type="button" class="btn btn-sm" (click)="reveal(r)" [disabled]="busy() || reason.trim().length < minReason" data-testid="ocr-text-unmask">
                    <app-icon name="lock" [size]="13" /> Show unmasked
                  </button>
                }
              </div>
              @if (text(); as t) {
                @if (t.resultId === r.id) {
                  <div class="pages" data-testid="ocr-text" [attr.data-unmasked]="t.unmasked">
                    <p class="small muted">
                      {{ t.notice }}
                      @if (t.unmaskedPurgedAt) { Unmasked text was deleted on {{ t.unmaskedPurgedAt | date: 'medium' }}. }
                      <button type="button" class="btn btn-sm btn-ghost" (click)="hide()">Hide</button>
                    </p>
                    @for (p of t.pages; track p.side) {
                      <h4>{{ page(r, p.side) }}</h4>
                      <ol [attr.data-side]="p.side">
                        @for (l of p.lines; track l.order) { <li>{{ l.text }}</li> }
                      </ol>
                    }
                  </div>
                }
              }
            }
          </article>
        }
        @if (error()) { <div class="alert alert-danger" role="alert">{{ error() }}</div> }
      </section>
    }
  `,
  styles: `
    article { padding: 8px 16px 14px; border-top: 1px solid var(--c-border); }
    h3 { font-size: 14px; margin: 4px 0; } h4 { font-size: 12px; margin: 8px 0 2px; }
    .small { font-size: 12px; } .reasons { color: var(--c-warning); margin: 2px 0; }
    .req { color: var(--c-danger); margin-left: 2px; }
    .status { font-size: 10.5px; font-weight: 800; }
    .status[data-status='USABLE'] { color: var(--c-success); }
    .status[data-status='AMBIGUOUS'] { color: var(--c-warning); }
    .status[data-status='UNAVAILABLE'] { color: var(--c-muted); }
    .candidates { margin: 4px 0 0; padding-left: 14px; font-size: 12px; }
    .checks { margin: 6px 0; padding-left: 16px; }
    .outcome { font-size: 10.5px; font-weight: 800; }
    .outcome[data-outcome='VALID'] { color: var(--c-success); }
    .outcome[data-outcome='INVALID'], .outcome[data-outcome='MISSING'] { color: var(--c-danger); }
    .outcome[data-outcome='UNCERTAIN'] { color: var(--c-warning); }
    .outcome[data-outcome='NOT_APPLICABLE'] { color: var(--c-muted); }
    .text { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; margin-top: 8px; }
    .text input { flex: 1; min-width: 240px; }
    .pages { margin-top: 6px; background: var(--c-surface-2); border-radius: 8px; padding: 6px 10px; }
    .pages ol { margin: 0; padding-left: 22px; font-family: ui-monospace, Consolas, monospace; font-size: 12px; white-space: pre-wrap; }
  `,
})
export class OcrDocumentsComponent implements OnDestroy {
  private readonly api = inject(AdminApiService);

  readonly sessionId = input.required<string>();
  /** Changes whenever the page reloads the session (for example after a decision), so the readings are fetched again. */
  readonly version = input<unknown>(null);

  readonly results = signal<OcrResult[]>([]);
  readonly text = signal<OcrText | null>(null);
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);
  readonly minReason = MIN_REASON;
  reason = '';
  private timer: ReturnType<typeof setTimeout> | null = null;

  constructor() {
    effect(() => {
      const id = this.sessionId();
      this.version();
      untracked(() => void this.load(id));
    });
  }

  private async load(id: string): Promise<void> {
    this.hide();
    try {
      this.results.set((await firstValueFrom(this.api.ocrResults(id))).filter((r) => r.isCurrent));
    } catch (e) {
      this.error.set((e as ApiError).message);
    }
  }

  name(r: OcrResult): string {
    return documentName(r.documentType);
  }

  page(r: OcrResult, side: string): string {
    return pageLabel(r.documentType, side);
  }

  shown(f: OcrField): string {
    return (f.isPrimaryIdentifier ? f.maskedValue : f.value) ?? '-';
  }

  provenance(f: OcrField): string {
    const parts = [f.side === 'BACK' ? 'page 2' : f.side ? 'page 1' : '', f.source ?? '', f.reconciliation ? RECONCILIATION[f.reconciliation] ?? f.reconciliation : ''];
    return [...parts, ...(f.notes ?? [])].filter(Boolean).join(' · ');
  }

  async show(r: OcrResult): Promise<void> {
    await this.fetch(() => this.api.ocrText(this.sessionId(), r.id));
  }

  async reveal(r: OcrResult): Promise<void> {
    const reason = this.reason.trim();
    if (reason.length < MIN_REASON) return;
    await this.fetch(() => this.api.unmaskOcrText(this.sessionId(), r.id, { reason }));
    this.reason = '';
  }

  private async fetch(call: () => ReturnType<AdminApiService['ocrText']>): Promise<void> {
    this.error.set(null);
    this.busy.set(true);
    try {
      const t = await firstValueFrom(call());
      this.stopTimer();
      this.text.set(t);
      if (t.unmasked) this.timer = setTimeout(() => this.hide(), Math.max(1, t.expiresInSeconds ?? 60) * 1000);
    } catch (e) {
      const err = e as ApiError;
      this.error.set(err.status === 403 ? 'Only Administrators can show unmasked text.' : err.message);
    } finally {
      this.busy.set(false);
    }
  }

  hide(): void {
    this.stopTimer();
    this.text.set(null);
  }

  private stopTimer(): void {
    if (this.timer !== null) clearTimeout(this.timer);
    this.timer = null;
  }

  ngOnDestroy(): void {
    this.hide();
  }
}
