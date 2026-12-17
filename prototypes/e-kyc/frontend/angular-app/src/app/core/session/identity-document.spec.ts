import { describeIdentityResult, IdentityPageResult } from './identity-document';

const base: IdentityPageResult = { status: 'REFUSED', code: '', documentType: null, missingPages: [], retryable: false, replayed: false };

describe('describeIdentityResult', () => {
  it('keeps uncertain, unsupported, unavailable and retryable apart', () => {
    const kinds = [
      describeIdentityResult({ ...base, code: 'UNCERTAIN_TYPE' }).kind,
      describeIdentityResult({ ...base, code: 'UNSUPPORTED_DOCUMENT' }).kind,
      describeIdentityResult({ ...base, status: 'TECHNICAL_FAILURE', code: 'UNAVAILABLE', retryable: true }).kind,
      describeIdentityResult({ ...base, status: 'TECHNICAL_FAILURE', code: 'SERVICE_ERROR' }).kind,
    ];
    expect(new Set(kinds).size).toBe(4);
  });

  it('names the missing pages and never claims verification', () => {
    const v = describeIdentityResult({ ...base, status: 'ESTABLISHED', code: 'IDENTIFIED', documentType: 'AADHAAR', missingPages: ['BACK'] });
    expect(v.kind).toBe('ACCEPTED');
    expect(v.message).toContain('back');
    expect(v.message.toLowerCase()).toContain('not been checked');
    for (const r of [v, describeIdentityResult({ ...base, code: 'UNCERTAIN_TYPE' })]) expect(r.message.toLowerCase()).not.toMatch(/verified|approved|passed/);
  });

  it('never offers a document type to choose', () => {
    expect(describeIdentityResult({ ...base, code: 'PAGE_TYPE_MISMATCH' }).message.toLowerCase()).not.toContain('choose');
  });
});
