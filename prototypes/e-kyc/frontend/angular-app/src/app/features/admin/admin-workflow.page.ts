import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, computed, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { WorkflowApiService } from '../../core/api/api.services';
import { AuthStore } from '../../core/auth/auth.store';
import {
  ApiError,
  StationConfiguration,
  StationKey,
  UpdateStationRequest,
  ValidationIssue,
  WorkflowDefinition,
  WorkflowValidationReport,
  WorkflowVersion,
  WorkflowVersionSummary,
} from '../../core/models/api.models';
import { MetroNavigatorComponent, MetroStation } from '../../shared/components/metro-navigator.component';
import { StatusBadgeComponent } from '../../shared/components/status-badge.component';
import { WorkflowRequirementsEditorComponent } from './workflow-requirements-editor.component';

/** Which optional settings are meaningful for each fixed station. */
const FIELDS: Record<StationKey, string[]> = {
  SESSION_INITIALIZATION: ['maxRetries', 'timeoutSeconds'],
  DOCUMENT_CAPTURE: ['requireBackSide', 'maxRetries', 'timeoutSeconds'],
  DOCUMENT_VERIFICATION: ['ocrEnabled', 'fraudCheckEnabled', 'minConfidence', 'maxRetries', 'failureAction'],
  SELFIE_CAPTURE: ['maxRetries', 'timeoutSeconds'],
  BIOMETRIC_VERIFICATION: ['faceMatchEnabled', 'livenessEnabled', 'minConfidence', 'livenessThreshold', 'maxRetries', 'failureAction'],
  VERIFICATION_RESULT: ['alwaysRequireManualReview'],
};

const MANDATORY: StationKey[] = ['SESSION_INITIALIZATION', 'VERIFICATION_RESULT'];

interface Confirmation {
  title: string;
  text: string;
  confirmLabel: string;
  action: () => Promise<string>;
}

@Component({
  selector: 'app-admin-workflow-page',
  imports: [ReactiveFormsModule, DatePipe, MetroNavigatorComponent, StatusBadgeComponent, WorkflowRequirementsEditorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './admin-workflow.page.html',
  styleUrl: './admin-workflow.page.scss',
})
export class AdminWorkflowPage implements OnInit {
  private readonly api = inject(WorkflowApiService);
  readonly auth = inject(AuthStore);

  readonly definitions = signal<WorkflowDefinition[]>([]);
  readonly selectedDefinitionId = signal<string | null>(null);
  readonly versions = signal<WorkflowVersionSummary[]>([]);
  readonly version = signal<WorkflowVersion | null>(null);
  readonly selectedKey = signal<StationKey>('DOCUMENT_CAPTURE');
  readonly busy = signal(false);
  readonly message = signal<{ kind: 'success' | 'danger'; text: string } | null>(null);
  readonly fieldErrors = signal<Record<string, string[]>>({});
  readonly publishNotes = signal('');
  readonly validation = signal<WorkflowValidationReport | null>(null);
  readonly requirementsDirty = signal(false);
  readonly confirmation = signal<Confirmation | null>(null);
  readonly panel = signal<'none' | 'create' | 'clone' | 'meta'>('none');

  readonly selectedDefinition = computed(() => this.definitions().find((d) => d.id === this.selectedDefinitionId()) ?? null);
  readonly definitionVersions = computed(() => {
    const code = this.selectedDefinition()?.code;
    return code ? this.versions().filter((v) => v.workflowCode === code) : this.versions();
  });
  readonly editable = computed(() => !!this.version()?.isEditable && this.auth.isAdministrator());
  readonly hasDraft = computed(() => this.definitionVersions().some((v) => v.status === 'DRAFT'));
  readonly station = computed(() => this.version()?.stations.find((s) => s.key === this.selectedKey()) ?? null);
  /** A published version of the default workflow: this is what new sessions use. */
  readonly activeForNewSessions = computed(() => {
    const v = this.version();
    return !!v && v.status === 'PUBLISHED' && v.isDefault && this.latestPublishedId() === v.id;
  });
  readonly latestPublishedId = computed(() => this.definitionVersions().find((v) => v.status === 'PUBLISHED')?.id ?? null);
  readonly canPublish = computed(() => this.editable() && !this.busy() && !(this.validation() && !this.validation()!.isValid));
  readonly metroStations = computed<MetroStation[]>(() =>
    (this.version()?.stations ?? []).map((s) => ({
      key: s.key,
      sequence: s.sequence,
      title: s.title,
      status: s.isEnabled ? 'PENDING' : 'SKIPPED',
      isEnabled: s.isEnabled,
    })),
  );

  readonly form = inject(FormBuilder).nonNullable.group({
    title: ['', [Validators.required, Validators.minLength(3), Validators.maxLength(80)]],
    instructions: ['', [Validators.required, Validators.maxLength(500)]],
    isEnabled: [true],
    requireBackSide: [false],
    ocrEnabled: [false],
    fraudCheckEnabled: [false],
    faceMatchEnabled: [false],
    livenessEnabled: [false],
    minConfidence: [0.75, [Validators.required, Validators.min(0.5), Validators.max(0.99)]],
    livenessThreshold: [0.75, [Validators.required, Validators.min(0.5), Validators.max(0.99)]],
    maxRetries: [2, [Validators.required, Validators.min(0), Validators.max(5)]],
    timeoutSeconds: [300, [Validators.required, Validators.min(30), Validators.max(3600)]],
    failureAction: ['MANUAL_REVIEW' as 'MANUAL_REVIEW' | 'FAIL_SESSION'],
    alwaysRequireManualReview: [false],
  });

  readonly createForm = inject(FormBuilder).nonNullable.group({
    code: ['', [Validators.required, Validators.pattern(/^[A-Za-z][A-Za-z0-9_]{2,63}$/)]],
    name: ['', [Validators.required, Validators.minLength(3), Validators.maxLength(128)]],
    description: ['', [Validators.maxLength(512)]],
  });

  readonly metaForm = inject(FormBuilder).nonNullable.group({
    name: ['', [Validators.required, Validators.minLength(3), Validators.maxLength(128)]],
    description: ['', [Validators.maxLength(512)]],
  });

  async ngOnInit(): Promise<void> {
    await this.refreshLists();
    const defs = this.definitions();
    const first = defs.find((d) => d.isDefault) ?? defs[0];
    if (first) await this.selectDefinition(first.id);
  }

  shows(field: string): boolean {
    return FIELDS[this.selectedKey()].includes(field);
  }

  isMandatory(): boolean {
    return MANDATORY.includes(this.selectedKey());
  }

  // loading

  async refreshLists(): Promise<void> {
    try {
      const [defs, versions] = await Promise.all([firstValueFrom(this.api.getDefinitions()), firstValueFrom(this.api.getVersions())]);
      this.definitions.set(defs);
      this.versions.set(versions);
    } catch (e) {
      this.fail(e);
    }
  }

  async loadVersions(): Promise<void> {
    await this.refreshLists();
  }

  async selectDefinition(id: string): Promise<void> {
    this.selectedDefinitionId.set(id);
    this.panel.set('none');
    const list = this.definitionVersions();
    const pick = list.find((v) => v.status === 'DRAFT') ?? list.find((v) => v.status === 'PUBLISHED') ?? list[0];
    if (pick) await this.openVersion(pick.id);
    else this.version.set(null);
  }

  async openVersion(id: string): Promise<void> {
    try {
      this.version.set(await firstValueFrom(this.api.getVersion(id)));
      this.validation.set(null);
      this.requirementsDirty.set(false);
      this.selectStation(this.selectedKey());
    } catch (e) {
      this.fail(e);
    }
  }

  selectStation(key: StationKey): void {
    this.selectedKey.set(key);
    this.fieldErrors.set({});
    const s = this.station();
    if (!s) return;
    this.form.reset({
      title: s.title,
      instructions: s.instructions,
      isEnabled: s.isEnabled,
      requireBackSide: s.requireBackSide,
      ocrEnabled: s.ocrEnabled,
      fraudCheckEnabled: s.fraudCheckEnabled,
      faceMatchEnabled: s.faceMatchEnabled,
      livenessEnabled: s.livenessEnabled,
      minConfidence: s.minConfidence,
      livenessThreshold: s.livenessThreshold,
      maxRetries: s.maxRetries,
      timeoutSeconds: s.timeoutSeconds,
      failureAction: s.failureAction,
      alwaysRequireManualReview: s.alwaysRequireManualReview,
    });
    if (this.editable()) this.form.enable();
    else this.form.disable();
    if (this.isMandatory()) this.form.controls.isEnabled.disable();
  }

  // drafts, clone, create

  async createDraft(): Promise<void> {
    const def = this.selectedDefinition();
    await this.run(async () => {
      const draft = await firstValueFrom(this.api.createDraft('Created from the workflow designer', def?.id ?? null));
      await this.refreshLists();
      await this.openVersion(draft.id);
      return `Draft v${draft.versionNumber} created. Edit stations and document requirements, then validate and publish.`;
    });
  }

  async cloneAsDraft(): Promise<void> {
    const v = this.version();
    if (!v || !this.auth.isAdministrator()) return;
    await this.run(async () => {
      const draft = await firstValueFrom(this.api.clone(v.id, { newCode: null, newName: null, notes: `Cloned from v${v.versionNumber}` }));
      await this.refreshLists();
      await this.openVersion(draft.id);
      return `Draft v${draft.versionNumber} cloned from v${v.versionNumber}.`;
    });
  }

  async cloneToNewWorkflow(): Promise<void> {
    const v = this.version();
    if (!v || this.createForm.invalid) {
      this.createForm.markAllAsTouched();
      return;
    }
    const raw = this.createForm.getRawValue();
    await this.run(async () => {
      const draft = await firstValueFrom(this.api.clone(v.id, { newCode: raw.code.trim(), newName: raw.name.trim(), notes: null }));
      await this.refreshLists();
      this.createForm.reset();
      this.panel.set('none');
      this.selectedDefinitionId.set(draft.workflowDefinitionId);
      await this.openVersion(draft.id);
      return `New workflow ${draft.workflowCode} created as a draft copy of ${v.workflowCode} v${v.versionNumber}. It is not the default.`;
    });
  }

  async createWorkflow(): Promise<void> {
    if (this.createForm.invalid) {
      this.createForm.markAllAsTouched();
      return;
    }
    const raw = this.createForm.getRawValue();
    await this.run(async () => {
      const draft = await firstValueFrom(
        this.api.createWorkflow({ code: raw.code.trim(), name: raw.name.trim(), description: raw.description.trim() || null }),
      );
      await this.refreshLists();
      this.createForm.reset();
      this.panel.set('none');
      this.selectedDefinitionId.set(draft.workflowDefinitionId);
      await this.openVersion(draft.id);
      return `Workflow ${draft.workflowCode} created with an empty draft v1. Add document requirements, validate and publish. It is not the default.`;
    });
  }

  openMeta(): void {
    const d = this.selectedDefinition();
    if (!d) return;
    this.metaForm.reset({ name: d.name, description: d.description ?? '' });
    this.panel.set('meta');
  }

  async saveMeta(): Promise<void> {
    const d = this.selectedDefinition();
    if (!d || this.metaForm.invalid) return;
    const raw = this.metaForm.getRawValue();
    await this.run(async () => {
      await firstValueFrom(this.api.updateMetadata(d.id, raw.name.trim(), raw.description.trim() || null));
      await this.refreshLists();
      this.panel.set('none');
      return 'Workflow name and description saved.';
    });
  }

  // stations and requirements

  async saveStation(): Promise<void> {
    const v = this.version();
    const s = this.station();
    if (!v || !s || !this.editable()) return;
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    const raw = this.form.getRawValue();
    const request: UpdateStationRequest = {
      ...raw,
      captureType: s.captureType,
      minConfidence: Number(raw.minConfidence),
      livenessThreshold: Number(raw.livenessThreshold),
      maxRetries: Number(raw.maxRetries),
      timeoutSeconds: Number(raw.timeoutSeconds),
    };
    await this.run(async () => {
      const updated = await firstValueFrom(this.api.updateStation(v.id, s.key, request));
      this.version.update((cur) => cur && { ...cur, stations: cur.stations.map((x) => (x.key === updated.key ? updated : x)) });
      this.validation.set(null);
      this.form.markAsPristine();
      return `${updated.title} saved to draft v${v.versionNumber}.`;
    });
  }

  /** Editing makes any earlier validation result stale, so it must not keep gating (or approving) a publish. */
  onRequirementsDirty(dirty: boolean): void {
    this.requirementsDirty.set(dirty);
    if (dirty) this.validation.set(null);
  }

  onRequirementsSaved(updated: WorkflowVersion): void {
    this.version.set(updated);
    this.validation.set(null);
    this.message.set({ kind: 'success', text: `Document requirements saved to draft v${updated.versionNumber}. Validate before publishing.` });
  }

  // validate / publish / default / retire

  async validate(): Promise<void> {
    const v = this.version();
    if (!v) return;
    await this.run(async () => {
      const report = await firstValueFrom(this.api.validate(v.id));
      this.validation.set(report);
      return report.isValid
        ? `Validation passed${report.warnings.length ? ` with ${report.warnings.length} warning(s)` : ''}.`
        : `Validation found ${report.errors.length} problem(s). Fix them before publishing.`;
    }, (text) => ({ kind: this.validation()?.isValid === false ? 'danger' : 'success', text }));
  }

  /** Validates on the server first; publishes only if the server reports the draft valid. Never changes the default. */
  async publish(): Promise<void> {
    const v = this.version();
    if (!v?.isEditable) return;
    if (this.requirementsDirty()) {
      this.message.set({ kind: 'danger', text: 'Save or reset your document requirement changes before publishing.' });
      return;
    }
    if (this.form.dirty && !confirm('You have unsaved station changes. Publish without them?')) return;
    this.busy.set(true);
    this.message.set(null);
    try {
      const report = await firstValueFrom(this.api.validate(v.id));
      this.validation.set(report);
      if (!report.isValid) {
        this.message.set({ kind: 'danger', text: `Not published: validation found ${report.errors.length} problem(s).` });
        return;
      }
      const published = await firstValueFrom(this.api.publish(v.id, this.publishNotes() || null));
      this.publishNotes.set('');
      await this.refreshLists();
      await this.openVersion(published.id);
      const isDefault = this.definitions().find((d) => d.id === published.workflowDefinitionId)?.isDefault;
      this.message.set({
        kind: 'success',
        text: isDefault
          ? `Version ${published.versionNumber} published. New sessions use it; running sessions keep their original version.`
          : `Version ${published.versionNumber} published. It is not used by new sessions until you set ${published.workflowName} as the default workflow.`,
      });
    } catch (e) {
      this.fail(e);
    } finally {
      this.busy.set(false);
    }
  }

  askSetDefault(d: WorkflowDefinition): void {
    this.confirmation.set({
      title: `Make "${d.name}" the default workflow?`,
      text: `New sessions will use the published version of ${d.name} (v${d.publishedVersion}). Sessions already started keep the workflow they began with. This does not publish anything.`,
      confirmLabel: 'Set as default',
      action: async () => {
        await firstValueFrom(this.api.setDefault(d.id));
        await this.refreshLists();
        return `${d.name} is now the default workflow for new sessions.`;
      },
    });
  }

  askRetire(): void {
    const v = this.version();
    const d = this.selectedDefinition();
    if (!v || v.status !== 'PUBLISHED') return;
    const only = d?.isDefault && this.latestPublishedId() === v.id;
    this.confirmation.set({
      title: `Retire ${v.workflowName} v${v.versionNumber}?`,
      text: only
        ? 'This is the published version new sessions use. After retiring it, new sessions cannot be started until another version is published. Sessions already started are not affected.'
        : 'Sessions already started are not affected. A retired version cannot be edited or re-published.',
      confirmLabel: 'Retire version',
      action: async () => {
        await firstValueFrom(this.api.retire(v.id));
        await this.refreshLists();
        await this.openVersion(v.id);
        return `Version ${v.versionNumber} retired.`;
      },
    });
  }

  askDiscard(): void {
    const v = this.version();
    if (!v?.isEditable) return;
    this.confirmation.set({
      title: `Discard draft v${v.versionNumber}?`,
      text: 'The draft and its unsaved and saved edits are deleted. Published versions are not affected.',
      confirmLabel: 'Discard draft',
      action: async () => {
        await firstValueFrom(this.api.discard(v.id));
        await this.refreshLists();
        const list = this.definitionVersions();
        const active = list.find((x) => x.status === 'PUBLISHED') ?? list[0];
        if (active) await this.openVersion(active.id);
        else this.version.set(null);
        return 'Draft discarded.';
      },
    });
  }

  async confirmAction(): Promise<void> {
    const c = this.confirmation();
    if (!c) return;
    this.confirmation.set(null);
    await this.run(c.action);
  }

  cancelConfirmation(): void {
    this.confirmation.set(null);
  }

  // view helpers

  /** Turns `requirements[1].sides` into the requirement's display name for the validation list. */
  describeIssue(issue: ValidationIssue): string {
    const m = /^requirements\[(\d+)\]\.?(.*)$/.exec(issue.field);
    const reqs = this.version()?.requirements ?? [];
    if (!m) return issue.field ? `${issue.field}: ${issue.message}` : issue.message;
    const r = reqs[Number(m[1])];
    const where = r ? `${r.name} (${r.key})` : `Requirement ${Number(m[1]) + 1}`;
    return `${where}${m[2] ? ` · ${m[2]}` : ''}: ${issue.message}`;
  }

  error(field: string): string | null {
    const key = `${this.selectedKey()}.${field}`;
    const errs = this.fieldErrors();
    return (errs[key] ?? errs[field] ?? errs[field.charAt(0).toUpperCase() + field.slice(1)])?.[0] ?? null;
  }

  readonly crossStationErrors = computed(() =>
    Object.entries(this.fieldErrors())
      .filter(([k]) => !k.startsWith(this.selectedKey() + '.'))
      .flatMap(([k, v]) => v.map((m) => `${k}: ${m}`)),
  );

  private async run(fn: () => Promise<string>, shape?: (text: string) => { kind: 'success' | 'danger'; text: string }): Promise<void> {
    this.busy.set(true);
    this.message.set(null);
    this.fieldErrors.set({});
    try {
      const text = await fn();
      this.message.set(shape ? shape(text) : { kind: 'success', text });
    } catch (e) {
      this.fail(e);
    } finally {
      this.busy.set(false);
    }
  }

  private fail(e: unknown): void {
    const err = e as ApiError;
    this.fieldErrors.set(err.fieldErrors ?? {});
    this.message.set({ kind: 'danger', text: err.message ?? 'Request failed.' });
  }

  trackStation(s: StationConfiguration): string {
    return s.key;
  }
}
