import fixtures from '../../../../../../shared/contracts/fixtures.json';
import {
  ASSESSMENT_SOURCE_VALUES, ASSESSMENT_TYPE_VALUES, AssessmentResult, CHECK_OUTCOME_VALUES, CONTRACT_VERSION,
} from './programme-contracts';

/** The same examples the .NET and Python tests read, so the three sides cannot drift apart unnoticed. */
describe('shared contract fixtures', () => {
  const assessment = fixtures.records.AssessmentResult as unknown as AssessmentResult;

  it('are made for the version these types were generated from', () => {
    expect(fixtures.contractVersion).toBe(CONTRACT_VERSION);
    expect(assessment.contractVersion).toBe(CONTRACT_VERSION);
  });

  it('use only outcomes, types and sources the types allow', () => {
    expect(CHECK_OUTCOME_VALUES).toContain(assessment.outcome);
    expect(ASSESSMENT_TYPE_VALUES).toContain(assessment.assessmentType);
    expect(ASSESSMENT_SOURCE_VALUES).toContain(assessment.source);
  });
});
