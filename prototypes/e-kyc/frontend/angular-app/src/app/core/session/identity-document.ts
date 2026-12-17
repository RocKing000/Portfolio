/**
 * The identified journey (no document-type chooser): the applicant submits a page and the SERVER decides what it is.
 * This file only words the server's answer. It never claims that a document was verified: a page being accepted means
 * "received and placed", nothing more. Wording distinguishes the four situations an applicant can act on differently.
 */
export type IdentityPageStatus = 'ESTABLISHED' | 'REPLACED' | 'PAGE_ACCEPTED' | 'REFUSED' | 'TECHNICAL_FAILURE';

export interface IdentityPageResult {
  status: IdentityPageStatus;
  code: string;
  documentType: string | null;
  missingPages: string[];
  retryable: boolean;
  replayed: boolean;
}

export type IdentityPageKind = 'ACCEPTED' | 'UNCERTAIN' | 'UNSUPPORTED' | 'UNAVAILABLE' | 'RETRY' | 'WRONG_PAGE' | 'CLOSED';

export interface IdentityPageView {
  kind: IdentityPageKind;
  /** What to tell the applicant. Never says the document is verified. */
  message: string;
  /** True when the same action may simply be tried again. */
  canRetry: boolean;
}

const PAGE_NAMES: Record<string, string> = {
  FRONT: 'front', BACK: 'back', INFO_PAGE: 'photo page', ADDRESS_PAGE: 'address page',
};

function pages(missing: string[]): string {
  return missing.map((m) => PAGE_NAMES[m] ?? m.toLowerCase()).join(' and ');
}

export function describeIdentityResult(r: IdentityPageResult): IdentityPageView {
  if (r.status === 'ESTABLISHED' || r.status === 'REPLACED' || r.status === 'PAGE_ACCEPTED') {
    const more = r.missingPages.length ? ` Please add the ${pages(r.missingPages)}.` : ' All pages have been received.';
    return { kind: 'ACCEPTED', message: `Page received.${more} It has not been checked yet.`, canRetry: false };
  }
  if (r.status === 'TECHNICAL_FAILURE') {
    return ['UNAVAILABLE', 'TIMEOUT', 'NOT_CONFIGURED', 'SIMULATED_ENGINE'].includes(r.code)
      ? { kind: 'UNAVAILABLE', message: 'We could not look at this page right now. Nothing was changed. Please try again in a moment.', canRetry: true }
      : { kind: 'RETRY', message: 'Something went wrong on our side. Nothing was changed. Please try again.', canRetry: true };
  }
  switch (r.code) {
    case 'UNCERTAIN_TYPE':
    case 'UNCERTAIN_ROLE':
      return { kind: 'UNCERTAIN', message: 'We could not tell what this page is. Please retake it in good light with the whole page in view.', canRetry: true };
    case 'UNSUPPORTED_DOCUMENT':
    case 'NOT_ACCEPTED_BY_WORKFLOW':
      return { kind: 'UNSUPPORTED', message: 'This looks like a document we cannot accept here. Please use an Aadhaar card, a PAN card or a passport.', canRetry: true };
    case 'PAGE_TYPE_MISMATCH':
    case 'PAGE_ROLE_MISMATCH':
    case 'ROLE_NOT_IN_ROUTE':
    case 'PRIMARY_PAGE_REQUIRED':
      return { kind: 'WRONG_PAGE', message: 'This is not the page we are waiting for. Please check which page is needed and try again.', canRetry: true };
    case 'SESSION_CLOSED':
    case 'ROUTE_ALREADY_COMPLETE':
      return { kind: 'CLOSED', message: 'No more pages are needed for this document.', canRetry: false };
    default:
      return { kind: 'RETRY', message: 'This page could not be used. Please try again.', canRetry: true };
  }
}
