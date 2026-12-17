import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { KycJourneyController } from '../../core/camera/kyc-journey.controller';
import { RequirementItem, RequirementItemState, RequirementProcessingStatus, RequirementSide, RequirementSideStatus } from '../../core/models/api.models';
import { IconComponent } from '../../shared/components/icon.component';

const ITEM_LABEL: Record<RequirementItemState, string> = {
  NOT_STARTED: 'To do',
  IN_PROGRESS: 'In progress',
  COMPLETE: 'Done',
  NEEDS_RECAPTURE: 'Retake needed',
  FAILED: 'Could not be completed',
  NOT_NEEDED: 'Not needed',
  SKIPPED: 'Skipped',
  UNVERIFIED: 'A person will check it',
};

/** What the applicant is told about processing. Wording never claims identity verification. */
const PROCESSING_LABEL: Partial<Record<RequirementProcessingStatus, string>> = {
  CAPTURED: 'Captured',
  PROCESSING: 'Extracting document details',
  VALIDATED: 'Document details extracted',
  MANUAL_REVIEW: 'Awaiting manual review',
  RECAPTURE_REQUIRED: 'Recapture required',
  FAILED: 'Could not be completed',
};

const REASON_LABEL: Record<string, string> = {
  DOCUMENT_TYPE_MISMATCH: 'This is not the requested document.',
  DOCUMENT_EXPIRED: 'This document has expired.',
  NO_DOCUMENT_DETECTED: 'No document was found in the photo.',
  UNSUPPORTED_DOCUMENT: 'This document type is not supported.',
};

const SIDE_LABEL: Record<RequirementSideStatus, string> = {
  PENDING: 'Waiting',
  CAPTURED: 'Captured',
  VERIFIED: 'Verified',
  NEEDS_RECAPTURE: 'Retake needed',
  MANUAL_REVIEW: 'With a reviewer',
  FAILED: 'Failed',
  SKIPPED: 'Skipped',
};

/**
 * Vertical document checklist for requirement-driven journeys. It only renders what the server computed
 * (order, next action, which sides may be captured, attempts left); it decides nothing. The camera workspace
 * beside it stays mounted: choosing a side only changes which side the next capture is sent to.
 */
@Component({
  selector: 'app-requirement-checklist',
  imports: [IconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (overview(); as o) {
      <section class="card checklist" data-testid="requirement-checklist" aria-labelledby="req-title">
        <div class="head">
          <h3 id="req-title">Your documents</h3>
          <span class="mono pct" data-testid="requirement-percent">{{ o.percentComplete }}%</span>
        </div>
        @if (o.blocked) {
          <div class="alert alert-danger" role="alert" data-testid="requirement-blocked"><app-icon name="alert" [size]="16" />A required document could not be completed.</div>
        }
        @if (summary(); as s) {
          <p class="processing-summary" data-testid="processing-summary" aria-live="polite">{{ s }}</p>
        }
        @if (choices().length) {
          <div class="choice" role="group" aria-labelledby="choice-title" data-testid="document-choice">
            <p id="choice-title"><strong>Which document will you use?</strong> Choose one. You do not need the others.</p>
            @for (item of choices(); track item.key) {
              <button type="button" class="btn" [attr.data-testid]="'choose-document-' + item.key" (click)="choose(item)">{{ item.name }}</button>
            }
          </div>
        }
        <ol class="items" [hidden]="choices().length > 0">
          @for (item of o.requirements; track item.key) {
            <li class="item" [attr.data-testid]="'req-' + item.key" [attr.data-state]="item.state" [class.current]="item.isCurrent" [class.muted-item]="item.state === 'NOT_NEEDED' || item.state === 'SKIPPED'">
              <div class="item-head">
                <span class="mark" aria-hidden="true">
                  @if (item.state === 'COMPLETE') { <app-icon name="check" [size]="14" [stroke]="3" /> } @else { {{ $index + 1 }} }
                </span>
                <span class="name">{{ item.name }}</span>
                <span class="tag">{{ item.isRequired ? 'Required' : 'Optional' }}</span>
                <span class="state" [attr.data-testid]="'req-state-' + item.key">{{ itemLabel(item.state) }}</span>
              </div>
              @if (processingLabel(item); as p) {
                <p class="processing" [attr.data-testid]="'processing-' + item.key" [attr.data-processing]="item.processingStatus">{{ p }}@if (reasonLabel(item); as why) {, {{ why }} }</p>
              }
              @if (item.canSkip) {
                @if (confirming() === item.key) {
                  <div class="skip-confirm" role="group" [attr.aria-label]="'Skip ' + item.name" [attr.data-testid]="'skip-confirm-' + item.key">
                    <span>Skip {{ item.name }}? You will not be asked for it again.</span>
                    <button type="button" class="btn btn-sm" [disabled]="ctrl.uploading()" [attr.data-testid]="'skip-yes-' + item.key" (click)="doSkip(item.key)">Yes, skip</button>
                    <button type="button" class="btn btn-sm" [disabled]="ctrl.uploading()" [attr.data-testid]="'skip-no-' + item.key" (click)="confirming.set(null)">Keep</button>
                  </div>
                } @else {
                  <button type="button" class="btn btn-sm skip" [disabled]="ctrl.uploading()" [attr.data-testid]="'skip-' + item.key" (click)="confirming.set(item.key)">Skip this optional document</button>
                }
              }
              @if (item.alternativeGroup && item.state !== 'NOT_NEEDED' && item.state !== 'COMPLETE') {
                <p class="note" data-testid="alternative-note">Any one of the documents in this group is enough.</p>
              }
              @if (item.state === 'NOT_NEEDED') {
                <p class="note">Another document already covers this requirement.</p>
              } @else if (item.state === 'SKIPPED') {
                <p class="note" data-testid="skipped-note">You chose to skip this optional document.</p>
              } @else if (item.instructions && (item.isCurrent || item.state === 'IN_PROGRESS')) {
                <p class="note">{{ item.instructions }}</p>
              }
              <ul class="sides">
                @for (side of item.sides; track side.sideKey) {
                  <li class="side" [attr.data-testid]="'side-' + item.key + '-' + side.sideKey" [attr.data-status]="side.status">
                    <span class="side-name">{{ side.label }}@if (!side.isRequired) { <span class="opt"> (optional)</span> }</span>
                    <span class="side-status">{{ sideLabel(side.status) }}</span>
                    <span class="attempts" [attr.data-testid]="'attempts-' + item.key + '-' + side.sideKey">
                      @if (side.attemptsUsed > 0 || item.maxAttempts > 1) { {{ side.remainingAttempts }} of {{ item.maxAttempts }} attempts left }
                    </span>
                    @if (isTarget(item, side)) {
                      <span class="here" data-testid="current-target">Capturing now</span>
                    } @else if (side.canCapture) {
                      <button type="button" class="btn btn-sm" [disabled]="ctrl.uploading()" [attr.data-testid]="'choose-' + item.key + '-' + side.sideKey"
                              (click)="ctrl.chooseTarget(item.key, side.sideKey)">{{ side.isRecapture ? 'Retake' : 'Use this document' }}</button>
                    } @else if (side.isRecapture && !side.canCapture && side.remainingAttempts === 0) {
                      <span class="locked" [attr.data-testid]="'exhausted-' + item.key + '-' + side.sideKey">No attempts left</span>
                    }
                  </li>
                }
              </ul>
            </li>
          }
        </ol>
        @if (nextUp(); as n) {
          <p class="next" data-testid="requirement-next" aria-live="polite">
            Next: <strong>{{ n.requirementName }}, {{ n.sideLabel }}</strong>@if (n.isRecapture) { (retake) }@if (n.isOptional) { (optional) }
          </p>
        }
      </section>
    }
  `,
  styles: `
    .checklist { padding: 16px 18px; display: flex; flex-direction: column; gap: 10px; }
    .choice { display: flex; flex-direction: column; gap: 8px; }
    .choice p { margin: 0; font-size: 13.5px; }
    .items[hidden] { display: none; }
    .head { display: flex; justify-content: space-between; align-items: center; }
    h3 { margin: 0; font-size: 16px; }
    .items { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 10px; }
    .item { border: 1px solid var(--c-border); border-radius: 10px; padding: 10px 12px; display: flex; flex-direction: column; gap: 6px; }
    .item.current { border-color: var(--c-primary); box-shadow: 0 0 0 2px color-mix(in srgb, var(--c-primary) 18%, transparent); }
    .item.muted-item { opacity: .6; }
    .item-head { display: flex; align-items: center; gap: 8px; font-size: 14px; }
    .mark { width: 22px; height: 22px; border-radius: 50%; border: 1px solid var(--c-border); display: inline-flex; align-items: center; justify-content: center; font-size: 12px; flex: none; }
    .item[data-state='COMPLETE'] .mark { background: var(--c-success); color: #fff; border-color: var(--c-success); }
    .name { font-weight: 600; flex: 1; }
    .tag { font-size: 11px; color: var(--c-text-2); text-transform: uppercase; letter-spacing: .04em; }
    .state { font-size: 12px; font-weight: 600; }
    .note { margin: 0; font-size: 12.5px; color: var(--c-text-2); }
    .sides { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 4px; }
    .side { display: grid; grid-template-columns: 1fr auto auto; gap: 4px 10px; align-items: center; font-size: 13px; }
    .side-status, .attempts { color: var(--c-text-2); font-size: 12px; }
    .attempts { grid-column: 1 / 2; grid-row: 2; }
    .side > :nth-child(4) { grid-column: 3; grid-row: 1 / span 2; }
    .opt { color: var(--c-text-2); }
    .here { font-weight: 600; color: var(--c-primary); font-size: 12px; }
    .locked { color: var(--c-danger); font-size: 12px; font-weight: 600; }
    .next { margin: 0; font-size: 13px; }
    .processing, .processing-summary { margin: 0; font-size: 12.5px; font-weight: 600; }
    .processing[data-processing='RECAPTURE_REQUIRED'], .processing[data-processing='FAILED'] { color: var(--c-danger); }
    .skip-confirm { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; font-size: 12.5px; }
    .pct { font-weight: 700; }
  `,
})
export class RequirementChecklistComponent {
  readonly ctrl = inject(KycJourneyController);
  readonly overview = computed(() => (this.ctrl.store.usesRequirements() ? this.ctrl.store.requirements() : null));

  /** Key of the optional requirement whose skip is awaiting the applicant's confirmation (UI-only; the server decides the skip). */
  readonly confirming = signal<string | null>(null);

  readonly choices = computed(() => (this.ctrl.store.usesRequirements() ? this.ctrl.store.documentChoices() : []));

  /** Aims the camera at the first side of the chosen document. The server still decides what it accepts. */
  choose(item: RequirementItem): void {
    const side = item.sides.find((s) => s.canCapture);
    if (side) this.ctrl.chooseTarget(item.key, side.sideKey);
  }

  /** What the camera will take next: the applicant's own choice where the server allows it, not the list order. */
  readonly nextUp = computed(() => {
    const o = this.overview();
    if (!o?.next || this.choices().length) return null;
    const t = this.ctrl.store.captureTarget();
    return t
      ? { requirementName: t.item.name, sideLabel: t.side.label, isRecapture: t.side.isRecapture, isOptional: !t.item.isRequired }
      : o.next;
  });

  async doSkip(key: string): Promise<void> {
    await this.ctrl.skipRequirement(key);
    this.confirming.set(null);
  }

  processingLabel(item: RequirementItem): string | null { return PROCESSING_LABEL[item.processingStatus] ?? null; }
  reasonLabel(item: RequirementItem): string | null {
    const code = item.processingReasons?.map((c) => REASON_LABEL[c]).find((l) => !!l);
    return code ?? null;
  }

  /** One line for the whole list; never a success message. Absent when nothing is pending. */
  readonly summary = computed(() => {
    const items = this.overview()?.requirements ?? [];
    const has = (s: RequirementProcessingStatus) => items.some((i) => i.processingStatus === s);
    if (has('RECAPTURE_REQUIRED')) return 'Some documents need to be captured again.';
    if (has('PROCESSING')) return 'Checking your documents…';
    if (has('MANUAL_REVIEW')) return 'Some documents are awaiting manual review.';
    return null;
  });

  itemLabel(s: RequirementItemState): string { return ITEM_LABEL[s]; }
  sideLabel(s: RequirementSideStatus): string { return SIDE_LABEL[s]; }

  isTarget(item: RequirementItem, side: RequirementSide): boolean {
    const t = this.ctrl.store.captureTarget();
    return !!t && t.item.key === item.key && t.side.sideKey === side.sideKey;
  }
}
