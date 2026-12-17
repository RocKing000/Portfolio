import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { KycJourneyController } from '../../core/camera/kyc-journey.controller';
import { CameraWorkspaceComponent } from './camera-workspace.component';

/** Accessibility of the applicant liveness step: announcements and keyboard operation. */
describe('CameraWorkspaceComponent: liveness accessibility', () => {
  function setUp() {
    const view = signal<object | null>(null);
    const prompt = signal<{ message: string; canRetry: boolean } | null>(null);
    const outcome = signal('');
    const ctrl = {
      camera: {
        status: signal('active'), resolution: signal(null), isActive: signal(true), supportsDeviceSelection: signal(false),
        facingMode: signal('user'), stream: signal(null), devices: signal([]), activeDeviceId: signal(null),
      },
      store: { usesRequirements: () => false, captureTarget: () => null, session: signal(null), busy: signal(false), reference: signal('R') },
      state: signal('SELFIE_CAPTURE'), guidance: signal({ headline: 'Look at the camera', overlay: 'face', tips: [] }),
      preview: signal(null), context: signal({}), infoRequest: signal(null), uploading: signal(false),
      livenessEnabled: signal(true), livenessView: view, livenessPrompt: prompt, livenessOutcome: outcome,
      isProcessing: signal(false), isDone: signal(false), isCapturing: signal(true), isPreviewing: signal(false),
      auto: signal({ phase: 'preparing', hint: '' }), setVideoElement: () => undefined,
      retryLiveness: vi.fn(() => prompt.set(null)), requestAssistedReview: vi.fn(),
    };
    TestBed.configureTestingModule({ providers: [{ provide: KycJourneyController, useValue: ctrl }] });
    const fixture = TestBed.createComponent(CameraWorkspaceComponent);
    const root = fixture.nativeElement as HTMLElement;
    document.body.appendChild(root);
    const byId = (id: string) => root.querySelector<HTMLElement>(`[data-testid="${id}"]`);
    fixture.detectChanges();
    return { fixture, ctrl, view, prompt, outcome, byId };
  }

  it('announces instructions, hints and the outcome in regions that exist before and after the step', () => {
    const t = setUp();
    const region = t.byId('liveness-announcement')!;
    const hints = t.byId('liveness-hint-announcement')!;
    expect(region.getAttribute('aria-live')).toBe('assertive');
    expect(hints.getAttribute('aria-live')).toBe('polite');
    expect(region.textContent).toBe('');

    t.view.set({ instruction: 'Slowly turn your head left.', hint: 'The other way.', completedActions: 1, totalActions: 3 });
    t.fixture.detectChanges();
    expect(t.byId('liveness-announcement')).toBe(region); // the same element, not one inserted with its text
    expect(region.textContent).toBe('Slowly turn your head left.');
    expect(hints.textContent).toBe('The other way.');
    expect(t.byId('liveness-instruction')!.getAttribute('aria-hidden')).toBe('true'); // said once, not twice

    t.view.set(null);
    t.ctrl.isCapturing.set(false);
    t.ctrl.state.set('COMPLETED');
    t.outcome.set('A reviewer will look at this session.');
    t.fixture.detectChanges();
    expect(region.textContent).toBe('A reviewer will look at this session.');
  });

  it('offers a person by keyboard at every point, and keeps focus when "Try again" goes away', () => {
    const t = setUp();
    const assist = t.byId('liveness-assist') as HTMLButtonElement;
    expect(assist.tagName).toBe('BUTTON');
    expect(assist.disabled).toBe(false);
    expect(assist.tabIndex).toBe(0);
    expect(document.getElementById(assist.getAttribute('aria-describedby')!)!.textContent).toContain('time limit');

    t.prompt.set({ message: 'We did not see the requested action in time.', canRetry: true });
    t.fixture.detectChanges();
    expect(t.byId('liveness-prompt')!.getAttribute('role')).toBe('alert');
    const retry = t.byId('liveness-retry') as HTMLButtonElement;
    retry.focus();
    retry.click();
    t.fixture.detectChanges();
    expect(t.ctrl.retryLiveness).toHaveBeenCalled();
    expect(document.activeElement).toBe(t.byId('liveness-assist'));
    (t.fixture.nativeElement as HTMLElement).remove();
  });

  it('shows the sentence of this attempt and says that no sound is recorded', () => {
    const t = setUp();
    expect(t.byId('liveness-read-aloud')).toBeNull();

    t.view.set({ instruction: 'Blink.', completedActions: 0, totalActions: 2, readAloud: 'Seven blue kites drift above the quiet market.' });
    t.fixture.detectChanges();
    const shown = t.byId('liveness-read-aloud')!.textContent!;
    expect(shown).toContain('Seven blue kites drift above the quiet market.');
    expect(shown).toContain('No sound is recorded or checked');
    (t.fixture.nativeElement as HTMLElement).remove();
  });
});
