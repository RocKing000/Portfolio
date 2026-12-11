import { TestBed } from '@angular/core/testing';
import { CameraService } from './camera.service';

/**
 * SIMULATED camera failures: getUserMedia is replaced by a stub that rejects with the DOMException names browsers
 * use. These tests cover the error mapping only; physical-hardware behaviour is validated by
 * tests/hardware/real-webcam.e2e.mjs.
 */
describe('CameraService (simulated getUserMedia)', () => {
  const original = Object.getOwnPropertyDescriptor(navigator, 'mediaDevices');
  let gum: ReturnType<typeof vi.fn>;
  let track: { stop: ReturnType<typeof vi.fn>; getSettings: () => object; addEventListener: () => void; readyState: string };

  function install(impl: () => Promise<MediaStream>) {
    gum = vi.fn(impl);
    Object.defineProperty(navigator, 'mediaDevices', {
      configurable: true,
      value: {
        getUserMedia: gum,
        enumerateDevices: async () => [{ kind: 'videoinput', deviceId: 'cam-1', label: 'Stub camera' }],
        addEventListener: () => undefined,
        removeEventListener: () => undefined,
      },
    });
  }

  function stream(): MediaStream {
    track = { stop: vi.fn(() => { track.readyState = 'ended'; }), getSettings: () => ({ deviceId: 'cam-1', width: 1280, height: 720 }), addEventListener: () => undefined, readyState: 'live' };
    return { getVideoTracks: () => [track], getTracks: () => [track] } as unknown as MediaStream;
  }

  const reject = (name: string) => () => Promise.reject(Object.assign(new Error(name), { name }));

  afterEach(() => {
    if (original) Object.defineProperty(navigator, 'mediaDevices', original);
    else delete (navigator as { mediaDevices?: unknown }).mediaDevices;
  });

  it.each([
    ['NotAllowedError', 'denied', /permission was denied/i],
    ['SecurityError', 'denied', /permission was denied/i],
    ['NotReadableError', 'in-use', /in use by another application/i],
    ['AbortError', 'in-use', /in use by another application/i],
    ['NotFoundError', 'unavailable', /No suitable camera/i],
    ['OverconstrainedError', 'unavailable', /No suitable camera/i],
    ['TypeError', 'error', /could not be started \(TypeError\)/],
  ])('maps %s to status "%s"', async (errorName, status, message) => {
    install(reject(errorName));
    const camera = TestBed.inject(CameraService);
    expect(await camera.start()).toBe(false);
    expect(camera.status()).toBe(status);
    expect(camera.error()).toMatch(message);
    expect(camera.isActive()).toBe(false);
  });

  it('starts, reports resolution and device, and stops every track', async () => {
    install(async () => stream());
    const camera = TestBed.inject(CameraService);
    expect(await camera.start({ facingMode: 'environment' })).toBe(true);
    expect(camera.status()).toBe('active');
    expect(camera.resolution()).toEqual({ width: 1280, height: 720 });
    expect(camera.devices().map((d) => d.label)).toEqual(['Stub camera']);

    camera.stop();
    expect(track.stop).toHaveBeenCalled();
    expect(camera.stream()).toBeNull();
    expect(camera.status()).toBe('idle');
  });

  it('a restart releases the previous stream before opening a new one', async () => {
    install(async () => stream());
    const camera = TestBed.inject(CameraService);
    await camera.start();
    const first = track;
    await camera.start();
    expect(first.stop).toHaveBeenCalled();
    expect(gum).toHaveBeenCalledTimes(2);
  });

  it('reports a missing mediaDevices API as unavailable', async () => {
    Object.defineProperty(navigator, 'mediaDevices', { configurable: true, value: undefined });
    const camera = TestBed.inject(CameraService);
    expect(await camera.start()).toBe(false);
    expect(['unavailable', 'insecure']).toContain(camera.status());
  });
});
