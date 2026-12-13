import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { WorkflowApiService } from '../../core/api/api.services';
import {
  ApiError,
  RequiredDocumentType,
  RequirementValidationPolicy,
  WorkflowRequirement,
  WorkflowVersion,
} from '../../core/models/api.models';

/**
 * Document types an administrator may pick. This mirrors the backend `RequiredDocumentType` enum (there is no catalogue
 * endpoint yet); the server validates every choice. ANY_SUPPORTED is deliberately absent: it is a legacy-compatible
 * value that cannot be chosen for new configuration.
 */
export const DOCUMENT_TYPES: { value: RequiredDocumentType; label: string }[] = [
  { value: 'AADHAAR', label: 'Aadhaar' },
  { value: 'PAN', label: 'PAN card' },
  { value: 'PASSPORT', label: 'Indian passport' },
  { value: 'DRIVING_LICENSE', label: 'Driving licence' },
  { value: 'VOTER_ID', label: 'Voter ID (EPIC)' },
];

/** Sides the backend accepts per document type; the first entry is the mandatory primary side. */
export const SIDES_BY_TYPE: Record<RequiredDocumentType, string[]> = {
  AADHAAR: ['FRONT', 'BACK'],
  PAN: ['FRONT', 'BACK'],
  DRIVING_LICENSE: ['FRONT', 'BACK'],
  VOTER_ID: ['FRONT', 'BACK'],
  PASSPORT: ['INFO_PAGE', 'ADDRESS_PAGE'],
  ANY_SUPPORTED: ['FRONT', 'BACK'],
};

const SIDE_LABELS: Record<string, string> = {
  FRONT: 'Front',
  BACK: 'Back',
  INFO_PAGE: 'Photo and details page',
  ADDRESS_PAGE: 'Address page',
};

const MAX_REQUIREMENTS = 8;

/** Sides the backend will not accept as optional: the first one, an Aadhaar's back and a passport's address page. */
function isFixedSide(type: RequiredDocumentType, sideKey: string, index: number): boolean {
  return index === 0 || (type === 'AADHAAR' && sideKey === 'BACK') || (type === 'PASSPORT' && sideKey === 'ADDRESS_PAGE');
}

interface EditSide {
  sideKey: string;
  label: string;
  instruction: string;
  isRequired: boolean;
}

interface EditRequirement {
  uid: number;
  key: string;
  name: string;
  documentType: RequiredDocumentType;
  isRequired: boolean;
  instructions: string;
  alternativeGroup: string;
  minOcrConfidence: string;
  minImageQuality: string;
  recaptureAllowed: boolean;
  maxAttempts: number;
  validationPolicy: RequirementValidationPolicy;
  /** Carried through unchanged: the server only checks their format, so they are shown but not edited here. */
  requiredFields: string[];
  sides: EditSide[];
}

let nextUid = 1;

/**
 * Editor for the document requirements of one workflow draft. Edits are held locally and are only sent when the
 * administrator saves; a failed save keeps every edit. Order is the position in the list (the server receives
 * display order and side sequence derived from it). The server decides what is valid.
 */
@Component({
  selector: 'app-workflow-requirements-editor',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <section class="card req" aria-labelledby="req-title">
      <div class="card-header">
        <h3 id="req-title">Document requirements <span class="muted small">(Document Capture station)</span></h3>
        @if (canEdit() && started()) {
          <button type="button" class="btn btn-sm" (click)="addRequirement()" [disabled]="items().length >= max || busy()" data-testid="add-requirement">Add requirement</button>
        }
      </div>

      <div class="card-body stack">
        <p class="notice" data-testid="stage-notice">
          Applicant-side capture of these requirements is <strong>not active yet</strong>: sessions still capture documents with the existing front/back flow,
          and the applicant API does not enforce capture order across requirements. This editor configures and stores the requirements only.
        </p>

        @if (!started()) {
          <div class="legacy" data-testid="legacy-notice">
            <strong>Legacy single-document capture.</strong>
            This version has no document requirements: the applicant presents one document (front, back by the station setting) and its type is read from the text.
            @if (canEdit()) {
              @if (confirmingSwitch()) {
                <div class="inline-confirm" role="alertdialog" aria-label="Switch to document requirements">
                  Switching this draft to document requirements cannot be undone for this draft (discard the draft to go back). Continue?
                  <button type="button" class="btn btn-sm btn-primary" (click)="startRequirements()" data-testid="confirm-switch">Switch this draft</button>
                  <button type="button" class="btn btn-sm" (click)="confirmingSwitch.set(false)">Cancel</button>
                </div>
              } @else {
                <button type="button" class="btn btn-sm" (click)="confirmingSwitch.set(true)" data-testid="enable-requirements">Configure document requirements</button>
              }
            }
          </div>
        } @else {
          @if (items().length === 0) {
            <p class="empty" data-testid="requirements-empty">No document requirements yet. Add at least one mandatory requirement before this version can be published.</p>
          }

          @if (error(); as e) {
            <div class="alert alert-danger" role="alert" data-testid="requirements-error">
              {{ e }}
              @for (m of fieldMessages(); track $index) { <div class="small">{{ m }}</div> }
              <div class="small">Your edits are kept. Fix the problem and save again.</div>
            </div>
          }

          <ol class="reqs">
            @for (r of items(); track r.uid; let i = $index) {
              <li class="card req-card" data-testid="req-card" [attr.aria-label]="'Requirement ' + (i + 1) + ': ' + r.name">
                <div class="req-head">
                  <span class="order" title="Position in the configured order">{{ i + 1 }}</span>
                  <strong>{{ r.name || 'Unnamed requirement' }}</strong>
                  <span class="chip">{{ r.isRequired ? 'Required' : 'Optional' }}</span>
                  @if (r.alternativeGroup.trim()) { <span class="chip alt">Alternative: {{ r.alternativeGroup.trim().toUpperCase() }}</span> }
                  <span class="grow"></span>
                  @if (canEdit()) {
                    <button type="button" class="btn btn-sm btn-ghost" (click)="moveRequirement(i, -1)" [disabled]="i === 0" [attr.aria-label]="'Move ' + r.name + ' up'" data-testid="req-up">↑</button>
                    <button type="button" class="btn btn-sm btn-ghost" (click)="moveRequirement(i, 1)" [disabled]="i === items().length - 1" [attr.aria-label]="'Move ' + r.name + ' down'" data-testid="req-down">↓</button>
                    <button type="button" class="btn btn-sm btn-danger-ghost" (click)="removeRequirement(i)" [attr.aria-label]="'Remove ' + r.name" data-testid="req-remove">Remove</button>
                  }
                </div>

                <div class="grid">
                  <div class="field">
                    <label [for]="'k' + r.uid">Requirement key</label>
                    <input [id]="'k' + r.uid" class="input mono" [value]="r.key" [disabled]="!canEdit()" (input)="patch(i, { key: val($event).toUpperCase() })" data-testid="req-key" />
                    <span class="hint">Capital letters, digits and _ · stays the same across versions</span>
                  </div>
                  <div class="field">
                    <label [for]="'n' + r.uid">Display name</label>
                    <input [id]="'n' + r.uid" class="input" [value]="r.name" [disabled]="!canEdit()" (input)="patch(i, { name: val($event) })" data-testid="req-name" />
                  </div>
                  <div class="field">
                    <label [for]="'t' + r.uid">Document type</label>
                    <select [id]="'t' + r.uid" class="input" [disabled]="!canEdit()" (change)="changeType(i, val($event))" data-testid="req-type">
                      @if (r.documentType === 'ANY_SUPPORTED') {
                        <option value="ANY_SUPPORTED" selected>Any supported document (legacy-compatible)</option>
                      }
                      @for (t of types; track t.value) {
                        <option [value]="t.value" [selected]="t.value === r.documentType">{{ t.label }}</option>
                      }
                    </select>
                    <span class="hint">OCR profile: <span class="mono">{{ r.documentType }}</span> (one profile per type)</span>
                  </div>
                  <div class="field">
                    <label [for]="'g' + r.uid">Alternative group <span class="muted">(optional)</span></label>
                    <input [id]="'g' + r.uid" class="input mono" [value]="r.alternativeGroup" [disabled]="!canEdit()" list="groups-list" placeholder="e.g. PROOF"
                           (input)="patch(i, { alternativeGroup: val($event).toUpperCase() })" data-testid="req-group" />
                    <span class="hint">Requirements sharing a group name are alternatives</span>
                  </div>
                  <div class="field span2">
                    <label [for]="'i' + r.uid">Applicant instructions</label>
                    <textarea [id]="'i' + r.uid" class="input" rows="2" maxlength="500" [value]="r.instructions" [disabled]="!canEdit()" (input)="patch(i, { instructions: val($event) })" data-testid="req-instructions"></textarea>
                  </div>

                  <label class="check"><input type="checkbox" [checked]="r.isRequired" [disabled]="!canEdit()" (change)="patch(i, { isRequired: chk($event) })" data-testid="req-required" /> Mandatory</label>
                  <label class="check"><input type="checkbox" [checked]="r.recaptureAllowed" [disabled]="!canEdit()" (change)="setRecapture(i, chk($event))" data-testid="req-recapture" /> Recapture allowed</label>

                  <div class="field">
                    <label [for]="'a' + r.uid">Maximum attempts</label>
                    <input [id]="'a' + r.uid" class="input" type="number" min="1" max="5" [value]="r.maxAttempts" [disabled]="!canEdit() || !r.recaptureAllowed" (input)="patch(i, { maxAttempts: +val($event) })" data-testid="req-attempts" />
                    <span class="hint">1 to 5 per side; exactly 1 when recapture is off</span>
                  </div>
                  <div class="field">
                    <label [for]="'v' + r.uid">Validation policy</label>
                    <select [id]="'v' + r.uid" class="input" [disabled]="!canEdit()" (change)="patch(i, { validationPolicy: policy($event) })" data-testid="req-policy">
                      <option value="STANDARD" [selected]="r.validationPolicy === 'STANDARD'">Standard</option>
                      <option value="ALWAYS_MANUAL_REVIEW" [selected]="r.validationPolicy === 'ALWAYS_MANUAL_REVIEW'">Always send to manual review</option>
                    </select>
                    <span class="hint">Masking, encryption, audit and expiry rules always apply</span>
                  </div>
                  <div class="field">
                    <label [for]="'mo' + r.uid">Minimum OCR confidence <span class="muted">(optional)</span></label>
                    <input [id]="'mo' + r.uid" class="input" type="number" step="0.01" min="0.5" max="0.99" [value]="r.minOcrConfidence" [disabled]="!canEdit()" placeholder="station default" (input)="patch(i, { minOcrConfidence: val($event) })" data-testid="req-min-ocr" />
                    <span class="hint">0.50 to 0.99; can only tighten the station minimum</span>
                  </div>
                  <div class="field">
                    <label [for]="'mq' + r.uid">Minimum image quality <span class="muted">(optional)</span></label>
                    <input [id]="'mq' + r.uid" class="input" type="number" step="0.01" min="0.5" max="0.99" [value]="r.minImageQuality" [disabled]="!canEdit()" placeholder="station default" (input)="patch(i, { minImageQuality: val($event) })" data-testid="req-min-quality" />
                    <span class="hint">0.50 to 0.99</span>
                  </div>
                  <div class="field span2" data-testid="req-required-fields">
                    <span class="label">Required fields</span>
                    @if (r.requiredFields.length) {
                      <span>@for (f of r.requiredFields; track f) { <span class="chip mono">{{ f }}</span> }</span>
                    } @else { <span class="muted small">None configured</span> }
                    <span class="hint">Read-only here. Field names are format-checked only; they are <strong>not</strong> validated against the OCR field catalogue, and extraction of a listed field is not guaranteed.</span>
                  </div>
                </div>

                <div class="sides" role="group" [attr.aria-label]="r.name + ' sides and pages'">
                  <div class="sides-head">
                    <strong>Sides / pages</strong>
                    <span class="muted small">Each side is configured and captured independently; capturing one never satisfies another.</span>
                    @if (canEdit()) {
                      <button type="button" class="btn btn-sm" (click)="addSide(i)" [disabled]="!canAddSide(r)" data-testid="add-side">Add side</button>
                    }
                  </div>
                  @for (s of r.sides; track s.sideKey; let j = $index) {
                    <div class="side-row" data-testid="side-row">
                      <span class="order small" title="Capture order within this requirement">{{ j + 1 }}</span>
                      <select class="input" [attr.aria-label]="'Side key ' + (j + 1) + ' of ' + r.name" [disabled]="!canEdit() || j === 0" (change)="patchSide(i, j, { sideKey: val($event) })" data-testid="side-key">
                        @for (k of sideKeyOptions(r, j); track k) { <option [value]="k" [selected]="k === s.sideKey">{{ k }}</option> }
                      </select>
                      <input class="input" [attr.aria-label]="'Side label ' + (j + 1) + ' of ' + r.name" [value]="s.label" [disabled]="!canEdit()" (input)="patchSide(i, j, { label: val($event) })" data-testid="side-label" placeholder="Label" />
                      <input class="input" [attr.aria-label]="'Side instruction ' + (j + 1) + ' of ' + r.name" [value]="s.instruction" [disabled]="!canEdit()" (input)="patchSide(i, j, { instruction: val($event) })" data-testid="side-instruction" placeholder="Instruction for the applicant (optional)" />
                      <label class="check"><input type="checkbox" [checked]="s.isRequired" [disabled]="!canEdit() || fixedSide(r.documentType, s.sideKey, j)" (change)="patchSide(i, j, { isRequired: chk($event) })" data-testid="side-required" /> Required</label>
                      @if (canEdit()) {
                        <button type="button" class="btn btn-sm btn-ghost" (click)="moveSide(i, j, -1)" [disabled]="j <= 1" [attr.aria-label]="'Move side ' + (j + 1) + ' up'" data-testid="side-up">↑</button>
                        <button type="button" class="btn btn-sm btn-ghost" (click)="moveSide(i, j, 1)" [disabled]="j === 0 || j === r.sides.length - 1" [attr.aria-label]="'Move side ' + (j + 1) + ' down'" data-testid="side-down">↓</button>
                        <button type="button" class="btn btn-sm btn-danger-ghost" (click)="removeSide(i, j)" [disabled]="r.sides.length === 1" [attr.aria-label]="'Remove side ' + (j + 1)" data-testid="side-remove">Remove</button>
                      }
                    </div>
                  }
                </div>
              </li>
            }
          </ol>

          <datalist id="groups-list">@for (g of groupNames(); track g) { <option [value]="g"></option> }</datalist>

          @if (groups().length) {
            <div class="groups" data-testid="group-summary">
              <strong>Alternative groups</strong>
              @for (g of groups(); track g.name) {
                <p>
                  <span class="mono">{{ g.name }}</span>: {{ g.members.join(' OR ') }}.
                  @if (g.members.length < 2) { <span class="warn">A group needs at least two requirements.</span> }
                  @else { Completing one of them satisfies the group; the others are then not asked for. }
                </p>
              }
            </div>
          }
        }
      </div>

      @if (canEdit() && started()) {
        <div class="actions">
          <span class="muted small" data-testid="req-dirty">{{ dirty() ? 'Unsaved requirement changes' : 'No unsaved changes' }}</span>
          <button type="button" class="btn" (click)="reset()" [disabled]="!dirty() || busy()" data-testid="reset-requirements">Reset</button>
          <button type="button" class="btn btn-primary" (click)="save()" [disabled]="!dirty() || busy()" data-testid="save-requirements">Save requirements</button>
        </div>
      }
    </section>
  `,
  styles: `
    .stack { display: flex; flex-direction: column; gap: 14px; }
    .notice { margin: 0; padding: 10px 12px; border-radius: 8px; background: #fff7e6; border: 1px solid #f5d48a; font-size: 12.5px; }
    .legacy { padding: 12px; border: 1px dashed var(--c-border); border-radius: 8px; display: flex; flex-direction: column; gap: 10px; align-items: flex-start; font-size: 13px; }
    .inline-confirm { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; padding: 8px 10px; background: #fff7e6; border-radius: 8px; }
    .empty { margin: 0; padding: 14px; border: 1px dashed var(--c-border); border-radius: 8px; text-align: center; color: var(--c-muted); }
    .reqs { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 14px; }
    .req-card { padding: 14px; }
    .req-head { display: flex; gap: 10px; align-items: center; flex-wrap: wrap; margin-bottom: 12px; }
    .grow { flex: 1; }
    .order { display: inline-grid; place-items: center; min-width: 26px; height: 26px; border-radius: 50%; background: var(--c-primary-50); color: var(--c-primary); font-weight: 800; font-size: 13px; }
    .order.small { min-width: 22px; height: 22px; font-size: 11.5px; }
    .chip { display: inline-block; padding: 2px 8px; margin: 0 4px 4px 0; border-radius: 999px; background: var(--c-surface-2); font-size: 11.5px; font-weight: 600; }
    .chip.alt { background: #e8f0ff; color: var(--c-primary); }
    .grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 14px 18px; }
    .span2 { grid-column: 1 / -1; }
    .hint { font-size: 11.5px; color: var(--c-muted); }
    .label { font-weight: 600; font-size: 13px; }
    .sides { margin-top: 14px; padding-top: 12px; border-top: 1px solid var(--c-border); display: flex; flex-direction: column; gap: 8px; }
    .sides-head { display: flex; gap: 10px; align-items: center; flex-wrap: wrap; .muted { flex: 1; } }
    .side-row { display: grid; grid-template-columns: auto 150px 1fr 1.5fr auto auto auto auto; gap: 8px; align-items: center; }
    .groups { padding: 10px 12px; background: var(--c-surface-2); border-radius: 8px; font-size: 13px; p { margin: 4px 0 0; } }
    .warn { color: #b42318; font-weight: 600; }
    .small { font-size: 12px; }
    .actions { display: flex; gap: 8px; justify-content: flex-end; align-items: center; padding: 12px 16px; border-top: 1px solid var(--c-border); .muted { margin-right: auto; } }
    @media (max-width: 900px) { .grid { grid-template-columns: 1fr; } .side-row { grid-template-columns: 1fr 1fr; } }
  `,
})
export class WorkflowRequirementsEditorComponent {
  private readonly api = inject(WorkflowApiService);

  readonly version = input.required<WorkflowVersion>();
  /** Administrator and an editable (draft) version. The server enforces both again. */
  readonly canEdit = input(false);
  readonly saved = output<WorkflowVersion>();
  readonly dirtyChange = output<boolean>();

  readonly types = DOCUMENT_TYPES;
  readonly max = MAX_REQUIREMENTS;

  readonly items = signal<EditRequirement[]>([]);
  readonly dirty = signal(false);
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);
  readonly fieldMessages = signal<string[]>([]);
  readonly confirmingSwitch = signal(false);
  private readonly switched = signal(false);

  /** True once the version has requirements, or an administrator chose to configure them on this draft. */
  readonly started = computed(() => this.version().usesRequirements || this.switched());

  private readonly versionId = computed(() => this.version().id);
  private readonly sourceRequirements = computed(() => this.version().requirements);

  readonly groupNames = computed(() => [...new Set(this.items().map((r) => r.alternativeGroup.trim().toUpperCase()).filter(Boolean))]);
  readonly groups = computed(() =>
    this.groupNames().map((name) => ({
      name,
      members: this.items().filter((r) => r.alternativeGroup.trim().toUpperCase() === name).map((r) => r.name || r.key),
    })),
  );

  constructor() {
    // Reload from the server copy only when the version or its saved requirements change (not on unrelated station edits).
    effect(() => {
      this.versionId();
      const source = this.sourceRequirements();
      untracked(() => this.load(source));
    });
  }

  // list operations

  addRequirement(): void {
    const type: RequiredDocumentType = 'AADHAAR';
    const key = this.uniqueKey(`${type}_ID`);
    this.mutate((list) => [...list, this.blank(key, type)]);
  }

  removeRequirement(i: number): void {
    this.mutate((list) => list.filter((_, idx) => idx !== i));
  }

  moveRequirement(i: number, dir: -1 | 1): void {
    this.mutate((list) => swap(list, i, i + dir));
  }

  changeType(i: number, value: string): void {
    const type = value as RequiredDocumentType;
    this.mutate((list) =>
      list.map((r, idx) => (idx === i ? { ...r, documentType: type, sides: this.defaultSides(type) } : r)),
    );
  }

  setRecapture(i: number, allowed: boolean): void {
    this.patch(i, allowed ? { recaptureAllowed: true } : { recaptureAllowed: false, maxAttempts: 1 });
  }

  patch(i: number, change: Partial<EditRequirement>): void {
    this.mutate((list) => list.map((r, idx) => (idx === i ? { ...r, ...change } : r)));
  }

  // sides

  canAddSide(r: EditRequirement): boolean {
    return r.sides.length < SIDES_BY_TYPE[r.documentType].length;
  }

  sideKeyOptions(r: EditRequirement, j: number): string[] {
    const used = new Set(r.sides.filter((_, idx) => idx !== j).map((s) => s.sideKey));
    return SIDES_BY_TYPE[r.documentType].filter((k) => !used.has(k));
  }

  readonly fixedSide = isFixedSide;

  addSide(i: number): void {
    const r = this.items()[i];
    const key = SIDES_BY_TYPE[r.documentType].find((k) => !r.sides.some((s) => s.sideKey === k));
    if (!key) return;
    this.mutate((list) =>
      list.map((x, idx) => (idx === i ? { ...x, sides: [...x.sides, { sideKey: key, label: SIDE_LABELS[key] ?? key, instruction: '', isRequired: isFixedSide(x.documentType, key, x.sides.length) }] } : x)),
    );
  }

  removeSide(i: number, j: number): void {
    this.mutate((list) => list.map((x, idx) => (idx === i && x.sides.length > 1 ? { ...x, sides: x.sides.filter((_, k) => k !== j) } : x)));
  }

  moveSide(i: number, j: number, dir: -1 | 1): void {
    // The primary (first) side is fixed: the server requires it to be first and mandatory.
    if (j + dir < 1 || j < 1) return;
    this.mutate((list) => list.map((x, idx) => (idx === i ? { ...x, sides: swap(x.sides, j, j + dir) } : x)));
  }

  patchSide(i: number, j: number, change: Partial<EditSide>): void {
    this.mutate((list) =>
      list.map((x, idx) => (idx === i ? { ...x, sides: x.sides.map((s, k) => (k === j ? { ...s, ...change } : s)) } : x)),
    );
  }

  // save / reset

  startRequirements(): void {
    this.switched.set(true);
    this.confirmingSwitch.set(false);
    this.items.set([]);
    this.setDirty(true);
  }

  reset(): void {
    this.error.set(null);
    this.fieldMessages.set([]);
    this.load(this.sourceRequirements());
  }

  async save(): Promise<void> {
    if (!this.canEdit() || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.fieldMessages.set([]);
    try {
      const updated = await firstValueFrom(this.api.setRequirements(this.version().id, { requirements: this.toPayload() }));
      this.setDirty(false);
      this.switched.set(false);
      this.saved.emit(updated);
    } catch (e) {
      const err = e as ApiError;
      this.error.set(err.message ?? 'The requirements could not be saved.');
      this.fieldMessages.set(Object.entries(err.fieldErrors ?? {}).flatMap(([k, v]) => v.map((m) => `${k}: ${m}`)));
      // Local edits stay as they are.
    } finally {
      this.busy.set(false);
    }
  }

  // helpers

  val(e: Event): string {
    return (e.target as HTMLInputElement).value;
  }

  chk(e: Event): boolean {
    return (e.target as HTMLInputElement).checked;
  }

  policy(e: Event): RequirementValidationPolicy {
    return this.val(e) as RequirementValidationPolicy;
  }

  private load(source: WorkflowRequirement[]): void {
    this.items.set(source.map(fromServer));
    this.setDirty(false);
  }

  private mutate(fn: (list: EditRequirement[]) => EditRequirement[]): void {
    if (!this.canEdit()) return;
    this.items.update(fn);
    this.setDirty(true);
  }

  private setDirty(value: boolean): void {
    this.dirty.set(value);
    this.dirtyChange.emit(value);
  }

  private uniqueKey(base: string): string {
    const used = new Set(this.items().map((r) => r.key));
    if (!used.has(base)) return base;
    let n = 2;
    while (used.has(`${base}_${n}`)) n++;
    return `${base}_${n}`;
  }

  private blank(key: string, type: RequiredDocumentType): EditRequirement {
    return {
      uid: nextUid++, key, name: DOCUMENT_TYPES.find((t) => t.value === type)?.label ?? key, documentType: type, isRequired: true,
      instructions: '', alternativeGroup: '', minOcrConfidence: '', minImageQuality: '', recaptureAllowed: true, maxAttempts: 2,
      validationPolicy: 'STANDARD', requiredFields: [], sides: this.defaultSides(type),
    };
  }

  private defaultSides(type: RequiredDocumentType): EditSide[] {
    const [primary, secondary] = SIDES_BY_TYPE[type];
    const sides: EditSide[] = [{ sideKey: primary, label: SIDE_LABELS[primary], instruction: '', isRequired: true }];
    // Cards usually need both faces and a passport needs its address page too; PAN defaults to the front only.
    if (secondary && type !== 'PAN' && type !== 'ANY_SUPPORTED')
      sides.push({ sideKey: secondary, label: SIDE_LABELS[secondary], instruction: '', isRequired: true });
    return sides;
  }

  private toPayload(): WorkflowRequirement[] {
    const num = (s: string): number | null => (s.trim() === '' || Number.isNaN(Number(s)) ? null : Number(s));
    return this.items().map((r, idx) => ({
      key: r.key.trim().toUpperCase(),
      name: r.name.trim(),
      documentType: r.documentType,
      isRequired: r.isRequired,
      displayOrder: idx + 1,
      instructions: r.instructions.trim() || null,
      alternativeGroup: r.alternativeGroup.trim().toUpperCase() || null,
      minOcrConfidence: num(r.minOcrConfidence),
      minImageQuality: num(r.minImageQuality),
      recaptureAllowed: r.recaptureAllowed,
      maxAttempts: r.recaptureAllowed ? r.maxAttempts : 1,
      ocrProfile: r.documentType,
      requiredFields: r.requiredFields,
      validationPolicy: r.validationPolicy,
      sides: r.sides.map((s, j) => ({
        sideKey: s.sideKey,
        label: s.label.trim(),
        instruction: s.instruction.trim() || null,
        sequence: j + 1,
        isRequired: isFixedSide(r.documentType, s.sideKey, j) || s.isRequired,
      })),
    }));
  }
}

function fromServer(r: WorkflowRequirement): EditRequirement {
  return {
    uid: nextUid++,
    key: r.key,
    name: r.name,
    documentType: r.documentType,
    isRequired: r.isRequired,
    instructions: r.instructions ?? '',
    alternativeGroup: r.alternativeGroup ?? '',
    minOcrConfidence: r.minOcrConfidence == null ? '' : String(r.minOcrConfidence),
    minImageQuality: r.minImageQuality == null ? '' : String(r.minImageQuality),
    recaptureAllowed: r.recaptureAllowed,
    maxAttempts: r.maxAttempts,
    validationPolicy: r.validationPolicy,
    requiredFields: [...r.requiredFields],
    sides: [...r.sides]
      .sort((a, b) => a.sequence - b.sequence)
      .map((s) => ({ sideKey: s.sideKey, label: s.label, instruction: s.instruction ?? '', isRequired: s.isRequired })),
  };
}

function swap<T>(list: T[], a: number, b: number): T[] {
  if (b < 0 || b >= list.length) return list;
  const copy = [...list];
  [copy[a], copy[b]] = [copy[b], copy[a]];
  return copy;
}
