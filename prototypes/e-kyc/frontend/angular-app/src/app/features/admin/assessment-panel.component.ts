import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { AssessmentItem, CaseAssessments, MissingAssessment } from '../../core/models/api.models';
import { AssessmentType, CheckOutcome } from '../../core/models/programme-contracts';

const BIOMETRIC: readonly AssessmentType[] = ['ACTIVE_LIVENESS', 'PRESENTATION_ATTACK', 'INJECTION_REPLAY', 'FACE_MATCH', 'SPOKEN_RESPONSE', 'AUDIO_VIDEO_SYNC'];

const OUTCOME_TEXT: Record<CheckOutcome, string> = {
  PASSED: 'Passed', FAILED: 'Failed', INCONCLUSIVE: 'Inconclusive', UNAVAILABLE: 'Unavailable', UNSUPPORTED: 'Unsupported',
  NOT_APPLICABLE: 'Not applicable', SIMULATED: 'SIMULATED',
};

interface Group { readonly title: string; readonly items: readonly AssessmentItem[]; }

/**
 * The recorded assessments of a case, per document and page, per comparison and per biometric question. It shows what the
 * backend decided about each and never works out an outcome of its own. Green means the backend found nothing against it.
 */
@Component({
  selector: 'app-assessment-panel',
  imports: [DatePipe],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <section class="card" data-testid="assessments">
      <div class="card-header">
        <h2>Assessments</h2>
        @if (canRefresh()) {
          <button type="button" class="btn btn-sm" (click)="refresh.emit()" data-testid="assessments-refresh">Run again</button>
        }
      </div>
      <div class="summary" [class.clear]="assessments().allMandatorySatisfied" data-testid="assessment-summary">
        @if (assessments().allMandatorySatisfied) {
          <strong>Every mandatory check is satisfied.</strong>
        } @else {
          <strong data-testid="assessment-unresolved">{{ unresolved() }} mandatory check(s) unresolved.</strong>
          <span class="muted">{{ countsText() }}</span>
        }
      </div>
      @if (assessments().missing.length) {
        <ul class="missing" data-testid="assessment-missing">
          @for (m of assessments().missing; track $index) { <li>Nothing recorded: {{ m.label }} {{ where(m) }}</li> }
        </ul>
      }
      @for (group of groups(); track group.title) {
        <h3>{{ group.title }}</h3>
        <div class="table-wrap"><table class="table">
          <thead><tr><th>Check</th><th>Outcome</th><th>Explanation</th><th>Source</th></tr></thead>
          <tbody>
            @for (i of group.items; track i.assessment.assessmentId) {
              <tr [attr.data-type]="i.assessment.assessmentType" [attr.data-outcome]="i.assessment.outcome">
                <td>{{ i.label }}@if (i.assessment.assessmentType === 'FACE_MATCH' && i.assessment.requirementKey) {
                  <span class="small"> · {{ documentName(i.assessment.requirementKey) }}</span> }
                  @if (i.assessment.pageKey) { <span class="muted small"> · {{ words(i.assessment.pageKey) }}</span> }
                  @if (i.assessment.fieldKey) { <span class="muted small"> · {{ field(i.assessment.fieldKey) }}</span> }
                  @if (!i.assessment.mandatory) { <span class="muted small"> (not mandatory)</span> }
                </td>
                <td><span class="outcome" [attr.data-tone]="tone(i)">{{ outcomeText(i) }}</span></td>
                <td class="small">{{ i.assessment.explanation }} <code>{{ i.assessment.reasonCode }}</code></td>
                <td class="small muted">{{ source(i) }}<br />{{ i.assessment.assessedAt | date: 'short' }} · {{ i.assessment.ruleVersion }}
                  @if (i.assessment.evidenceRefs.length) { <br />{{ i.assessment.evidenceRefs.length }} image(s): {{ shortRefs(i) }} }
                </td>
              </tr>
            }
          </tbody>
        </table></div>
      }
      @if (assessments().sourceValues.length) {
        <h3>Compared values, as each document gives them</h3>
        <div class="table-wrap"><table class="table" data-testid="source-values">
          <thead><tr><th>Field</th><th>Document</th><th>Page</th><th>Value</th></tr></thead>
          <tbody>
            @for (v of assessments().sourceValues; track $index) {
              <tr>
                <td>{{ v.label }}</td>
                <td>{{ documentName(v.requirementKey) }} <span class="muted small">{{ words(v.documentType) }}</span></td>
                <td class="small">{{ v.side ? words(v.side) : '-' }}</td>
                <td>{{ v.value ?? 'Not read, or deleted' }}@if (v.status && v.status !== 'USABLE') { <span class="muted small"> ({{ v.status.toLowerCase() }})</span> }</td>
              </tr>
            }
          </tbody>
        </table></div>
      }
    </section>
  `,
  styles: `
    h3 { font-size: 13px; margin: 14px 16px 4px; }
    .summary { padding: 10px 16px; display: flex; gap: 10px; flex-wrap: wrap; background: var(--c-warning-50); font-size: 12.5px; }
    .summary.clear { background: var(--c-surface-2); }
    .missing { margin: 8px 16px; padding-left: 16px; font-size: 12.5px; color: var(--c-danger); }
    .table-wrap { overflow-x: auto; }
    .small { font-size: 12px; }
    td:last-child { min-width: 190px; }
    code { font-size: 11px; color: var(--c-muted); }
    .outcome { font-weight: 700; font-size: 12px; white-space: nowrap; }
    .outcome[data-tone='good'] { color: var(--c-success); }
    .outcome[data-tone='open'] { color: var(--c-warning); }
    .outcome[data-tone='bad'] { color: var(--c-danger); }
    .outcome[data-tone='none'] { color: var(--c-muted); }
  `,
})
export class AssessmentPanelComponent {
  readonly assessments = input.required<CaseAssessments>();
  readonly canRefresh = input(false);
  readonly refresh = output<void>();

  readonly groups = computed<Group[]>(() => {
    const items = this.assessments().items;
    const documents = new Map<string, AssessmentItem[]>();
    for (const i of items) {
      const { assessmentType, requirementKey } = i.assessment;
      if (BIOMETRIC.includes(assessmentType) || assessmentType === 'CROSS_DOCUMENT') continue;
      const key = requirementKey ?? '';
      documents.set(key, [...(documents.get(key) ?? []), i]);
    }
    const groups: Group[] = [...documents].map(([key, list]) => ({ title: this.documentName(key), items: list }));
    const cross = items.filter((i) => i.assessment.assessmentType === 'CROSS_DOCUMENT');
    if (cross.length) groups.push({ title: 'Agreement between documents', items: cross });
    const biometric = items.filter((i) => BIOMETRIC.includes(i.assessment.assessmentType));
    if (biometric.length) groups.push({ title: 'Biometric checks', items: biometric });
    return groups;
  });

  readonly unresolved = computed(
    () => this.assessments().missing.length + this.assessments().items.filter((i) => i.assessment.mandatory && i.problem).length,
  );

  readonly countsText = computed(() => {
    const counts = new Map<CheckOutcome, number>();
    for (const i of this.assessments().items.filter((x) => !x.historical)) counts.set(i.assessment.outcome, (counts.get(i.assessment.outcome) ?? 0) + 1);
    return [...counts].map(([outcome, n]) => `${n} ${OUTCOME_TEXT[outcome].toLowerCase()}`).join(' · ');
  });

  /** A reported pass the backend does not accept is never shown as a pass, and history is named as history. */
  outcomeText(i: AssessmentItem): string {
    if (i.problem === 'STALE') return 'Out of date';
    if (i.historical) return `Earlier result: ${OUTCOME_TEXT[i.assessment.outcome].toLowerCase()}`;
    if (i.problem && i.assessment.outcome === 'PASSED') return 'Not accepted';
    return OUTCOME_TEXT[i.assessment.outcome];
  }

  tone(i: AssessmentItem): 'good' | 'open' | 'bad' | 'none' {
    const outcome = i.assessment.outcome;
    if (outcome === 'FAILED' || outcome === 'SIMULATED') return 'bad';
    if (i.problem) return i.assessment.mandatory ? 'open' : 'none';
    return outcome === 'PASSED' ? 'good' : 'none';
  }

  source(i: AssessmentItem): string {
    const provider = i.assessment.providerRef;
    if (!provider) return i.assessment.source === 'NONE' ? 'No implementation' : 'Backend rules';
    return [provider.provider, provider.model, provider.version].filter((x, n, all) => x && all.indexOf(x) === n).join(' · ');
  }

  shortRefs(i: AssessmentItem): string {
    return i.assessment.evidenceRefs.map((r) => r.slice(0, 8)).join(', ');
  }

  where(m: MissingAssessment): string {
    return [m.requirementKey ? this.documentName(m.requirementKey) : '', m.pageKey ? this.words(m.pageKey) : ''].filter(Boolean).join(', ');
  }

  documentName(key: string): string {
    return key === 'DOCUMENT' || key === '' ? 'Identity document' : this.words(key);
  }

  field(key: string): string {
    return this.words(key.replace('person.', ''));
  }

  words(value: string): string {
    return value.replaceAll('_', ' ').toLowerCase().replace(/^./, (c) => c.toUpperCase());
  }
}
