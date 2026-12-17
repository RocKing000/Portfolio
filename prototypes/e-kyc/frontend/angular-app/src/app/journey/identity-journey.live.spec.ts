import { HttpInterceptorFn, provideHttpClient, withInterceptors } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { authInterceptor, errorInterceptor, sessionTokenInterceptor } from '../core/interceptors/interceptors';
import { ApiError } from '../core/models/api.models';
import { KycSessionStore } from '../core/session/kyc-session.store';

/**
 * SCRIPTED ORCHESTRATION TEST. The real Angular store, interceptors and API service against the real backend over HTTP, with
 * scripted identification, a test-double processing service and synthetic bytes. It proves the two sides agree on the journey;
 * it says nothing about whether any document is recognised or verified. No camera or screen component takes part.
 *
 * Skipped unless started by the backend harness (Kyc.Tests, AngularJourneyTests), which supplies the address and the images.
 */
const env = (globalThis as unknown as { process?: { env: Record<string, string | undefined> } }).process?.env ?? {};
const BASE = env['EKYC_JOURNEY_URL'];

const toBackend: HttpInterceptorFn = (req, next) => next(req.url.startsWith('/api') ? req.clone({ url: BASE + req.url }) : req);

describe.skipIf(!BASE)('identified journey against a controlled backend (scripted)', () => {
  let store: KycSessionStore;

  beforeEach(() => {
    sessionStorage.clear();
    TestBed.configureTestingModule({
      providers: [provideRouter([]), provideHttpClient(withInterceptors([errorInterceptor, authInterceptor, sessionTokenInterceptor, toBackend]))],
    });
    store = TestBed.inject(KycSessionStore);
  });

  function image(kind: string): Blob {
    const base64 = (JSON.parse(env['EKYC_JOURNEY_IMAGES']!) as Record<string, string>)[kind];
    return new Blob([Uint8Array.from(atob(base64), (c) => c.charCodeAt(0))], { type: 'image/jpeg' });
  }

  async function begin(): Promise<void> {
    await store.create();
    await store.start({});
    await store.loadRequirements();
    expect(store.documentChoices()).toEqual([]); // no document-type chooser
  }

  const send = (kind: string) => store.captureRequirement(store.captureTarget()!, image(kind));
  const failed = async (kind: string): Promise<ApiError> => {
    try {
      await send(kind);
    } catch (e) {
      return e as ApiError;
    }
    throw new Error(`${kind} was expected to be refused`);
  };
  const wanted = () => store.captureTarget()?.side.sideKey ?? null;

  function expectDocumentCaptured(type: string): void {
    expect(wanted()).toBeNull();
    expect(store.requirements()!.requirements[0].documentType).toBe(type);
    expect(store.session()!.currentStation).toBe('SELFIE_CAPTURE');
    expect(store.session()!.isTerminal).toBe(false);
  }

  it('Aadhaar: an unrecognised page, the front, a wrong page, then the back', async () => {
    await begin();
    const unsure = await failed('unsure');
    expect([unsure.status, unsure.code]).toEqual([409, 'UNCERTAIN_TYPE']);
    expect(wanted()).toBe('ANY_PAGE');

    await send('aadhaarFront');
    expect(wanted()).toBe('BACK');
    const wrong = await failed('panFront');
    expect(wrong.code).toBe('NOT_ACCEPTED_BY_WORKFLOW'); // only the chosen document is permitted for a later page
    expect(wrong.message).toMatch(/not the page we are waiting for/i);
    expect(wanted()).toBe('BACK');

    await send('aadhaarBack');
    expectDocumentCaptured('AADHAAR');
  });

  it('PAN: the service unavailable, then a single page', async () => {
    await begin();
    const down = await failed('down');
    expect([down.status, down.code]).toEqual([503, 'UNAVAILABLE']);
    expect(down.message).toMatch(/could not look at this page right now/i);
    expect(wanted()).toBe('ANY_PAGE');

    await send('panFront');
    expectDocumentCaptured('PAN');
  });

  it('Passport: the photo page, a failure on the second page, then the address page', async () => {
    await begin();
    await send('passportInfo');
    expect(wanted()).toBe('ADDRESS_PAGE');
    const down = await failed('down');
    expect(down.status).toBe(503);
    expect(wanted()).toBe('ADDRESS_PAGE');

    await send('passportAddress');
    expectDocumentCaptured('PASSPORT');
  });
});
