import { ComponentFixture, TestBed } from '@angular/core/testing';
import { AssessmentItem, CaseAssessments } from '../../core/models/api.models';
import { AssessmentType, CheckOutcome } from '../../core/models/programme-contracts';
import { AssessmentPanelComponent } from './assessment-panel.component';

let serial = 0;
function item(type: AssessmentType, outcome: CheckOutcome, problem: string | null, mandatory = true,
  requirementKey?: string): AssessmentItem {
  serial++;
  return {
    label: type,
    problem,
    assessment: {
      contractVersion: 'x', assessmentId: `a${serial}`, caseId: 'c', assessmentType: type, requirementKey, mandatory, outcome,
      reasonCode: 'SYNTHETIC', explanation: 'Synthetic.', evidenceRefs: [], source: 'NONE', ruleVersion: 'r', policyVersion: 'p',
      assessedAt: '2026-12-14T10:00:00Z', idempotencyKey: `k${serial}`, revision: 1,
    },
  };
}

describe('AssessmentPanelComponent', () => {
  let fixture: ComponentFixture<AssessmentPanelComponent>;

  function show(assessments: Partial<CaseAssessments>, canRefresh = false): HTMLElement {
    fixture = TestBed.createComponent(AssessmentPanelComponent);
    fixture.componentRef.setInput('assessments', {
      allMandatorySatisfied: false, items: [], missing: [], sourceValues: [], ...assessments,
    });
    fixture.componentRef.setInput('canRefresh', canRefresh);
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
  }

  const outcomeOf = (host: HTMLElement, type: string) => host.querySelector(`tr[data-type="${type}"] .outcome`)!;

  it('never shows a pass the backend does not accept as a pass', () => {
    const host = show({ items: [item('FACE_MATCH', 'PASSED', 'NOT_APPROVED'), item('ACTIVE_LIVENESS', 'PASSED', 'STALE')] });

    expect(outcomeOf(host, 'FACE_MATCH').textContent).toContain('Not accepted');
    expect(outcomeOf(host, 'ACTIVE_LIVENESS').textContent).toContain('Out of date');
    expect(host.querySelectorAll('[data-tone="good"]').length).toBe(0);
  });

  it('names an earlier attempt\'s result as history, never as a pass, and does not count it as current', () => {
    const host = show({
      items: [{ ...item('ACTIVE_LIVENESS', 'PASSED', 'MISMATCHED'), historical: true },
        { ...item('PRESENTATION_ATTACK', 'PASSED', 'MISMATCHED'), historical: true },
        item('INJECTION_REPLAY', 'UNAVAILABLE', 'UNAVAILABLE')],
    });

    expect(outcomeOf(host, 'ACTIVE_LIVENESS').textContent).toContain('Earlier result: passed');
    expect(outcomeOf(host, 'ACTIVE_LIVENESS').getAttribute('data-tone')).not.toBe('good');
    expect(host.querySelectorAll('[data-tone="good"]').length).toBe(0);
    expect(host.querySelector('.summary')!.textContent).not.toContain('passed');
  });

  it('labels simulated, unavailable, unsupported and failed results for what they are', () => {
    const host = show({
      items: [item('PRESENTATION_ATTACK', 'SIMULATED', 'SIMULATED'), item('INJECTION_REPLAY', 'UNAVAILABLE', 'UNAVAILABLE'),
        item('DOCUMENT_ISSUER', 'UNSUPPORTED', 'UNSUPPORTED', true, 'PAN'), item('FACE_MATCH', 'FAILED', 'FAILED')],
    });

    expect(outcomeOf(host, 'PRESENTATION_ATTACK').textContent).toContain('SIMULATED');
    expect(outcomeOf(host, 'PRESENTATION_ATTACK').getAttribute('data-tone')).toBe('bad');
    expect(outcomeOf(host, 'INJECTION_REPLAY').textContent).toContain('Unavailable');
    expect(outcomeOf(host, 'DOCUMENT_ISSUER').textContent).toContain('Unsupported');
    expect(outcomeOf(host, 'FACE_MATCH').getAttribute('data-tone')).toBe('bad');
  });

  it('counts what is unresolved, including checks with nothing recorded, and is not marked clear', () => {
    const host = show({
      items: [item('OCR_EXTRACTION', 'INCONCLUSIVE', 'INCONCLUSIVE', true, 'PAN'), item('DOCUMENT_ISSUER', 'UNSUPPORTED', 'UNSUPPORTED', false, 'PAN')],
      missing: [{ assessmentType: 'PRESENTATION_ATTACK', label: 'Presentation-attack detection', requirementKey: null, pageKey: null }],
    });

    expect(host.querySelector('[data-testid="assessment-unresolved"]')!.textContent).toContain('2 mandatory');
    expect(host.querySelector('[data-testid="assessment-missing"]')!.textContent).toContain('Presentation-attack detection');
    expect(host.querySelector('.summary')!.classList).not.toContain('clear');
  });

  it('groups by document, comparison and biometric check, and offers a rerun only when allowed', () => {
    const items = [item('OCR_EXTRACTION', 'INCONCLUSIVE', 'INCONCLUSIVE', true, 'PAN_ID'), item('CROSS_DOCUMENT', 'FAILED', 'FAILED'),
      item('ACTIVE_LIVENESS', 'INCONCLUSIVE', 'INCONCLUSIVE')];

    const host = show({ items });
    expect([...host.querySelectorAll('h3')].map((h) => h.textContent)).toEqual(['Pan id', 'Agreement between documents', 'Biometric checks']);
    expect(host.querySelector('[data-testid="assessments-refresh"]')).toBeNull();

    expect(show({ items }, true).querySelector('[data-testid="assessments-refresh"]')).not.toBeNull();
  });
});
