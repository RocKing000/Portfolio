import { Injectable, NgZone, OnDestroy, computed, inject, signal } from '@angular/core';
import { FrameSample } from './auto-capture';

export type CameraStatus = 'idle' | 'requesting' | 'active' | 'denied' | 'unavailable' | 'in-use' | 'insecure' | 'error';
export type FacingMode = 'environment' | 'user';

export interface CapturedFrame {
  blob: Blob;
  dataUrl: string;
  width: number;
  height: number;
}

export interface CameraDevice {
  deviceId: string;
  label: string;
}

/**
 * Thin wrapper around navigator.mediaDevices. Owns the MediaStream and guarantees that every
 * track is stopped on stop(), on page hide/unload and when the service is destroyed.
 */
@Injectable({ providedIn: 'root' })
export class CameraService implements OnDestroy {
  private readonly zone = inject(NgZone);

  readonly status = signal<CameraStatus>('idle');
  readonly error = signal<string | null>(null);
  readonly stream = signal<MediaStream | null>(null);
  readonly devices = signal<CameraDevice[]>([]);
  readonly activeDeviceId = signal<string | null>(null);
  readonly facingMode = signal<FacingMode>('environment');
  readonly resolution = signal<{ width: number; height: number } | null>(null);
  /** Counts devices being plugged in or removed, so a lost camera can be picked up again. */
  readonly deviceChanges = signal(0);
  private sampler: HTMLCanvasElement | null = null;
  readonly isActive = computed(() => this.status() === 'active');
  readonly supportsDeviceSelection = computed(() => this.devices().length > 1);

  private readonly onPageHide = () => this.stop();
  private readonly onDeviceChange = () => this.zone.run(() => void this.handleDeviceChange());

  constructor() {
    if (typeof window !== 'undefined') {
      window.addEventListener('pagehide', this.onPageHide);
      window.addEventListener('beforeunload', this.onPageHide);
      navigator.mediaDevices?.addEventListener?.('devicechange', this.onDeviceChange);
    }
  }

  get isSupported(): boolean {
    return typeof navigator !== 'undefined' && !!navigator.mediaDevices?.getUserMedia;
  }

  /** Requests permission (if needed) and starts the stream. Resolves true when the camera is live. */
  async start(options: { deviceId?: string | null; facingMode?: FacingMode } = {}): Promise<boolean> {
    if (!this.isSupported) {
      const insecure = typeof window !== 'undefined' && !window.isSecureContext;
      this.fail(insecure ? 'insecure' : 'unavailable',
        insecure
          ? 'Camera access requires a secure context (https or http://localhost).'
          : 'This browser does not support camera access.');
      return false;
    }

    this.stopTracks();
    this.status.set('requesting');
    this.error.set(null);
    if (options.facingMode) this.facingMode.set(options.facingMode);

    const deviceId = options.deviceId ?? null;
    const video: MediaTrackConstraints = {
      width: { ideal: 1920 },
      height: { ideal: 1080 },
      ...(deviceId ? { deviceId: { exact: deviceId } } : { facingMode: { ideal: this.facingMode() } }),
    };

    try {
      const stream = await navigator.mediaDevices.getUserMedia({ video, audio: false });
      const track = stream.getVideoTracks()[0];
      const settings = track?.getSettings() ?? {};
      track?.addEventListener('ended', () =>
        this.zone.run(() => {
          if (this.stream() === stream) this.fail('error', 'The camera was disconnected or stopped.');
        }),
      );
      this.stream.set(stream);
      this.activeDeviceId.set(settings.deviceId ?? deviceId);
      this.resolution.set(settings.width && settings.height ? { width: settings.width, height: settings.height } : null);
      this.status.set('active');
      await this.refreshDevices();
      return true;
    } catch (e) {
      this.handleError(e);
      return false;
    }
  }

  async switchDevice(deviceId: string): Promise<boolean> {
    return this.start({ deviceId });
  }

  async switchFacingMode(mode: FacingMode): Promise<boolean> {
    if (this.facingMode() === mode && this.isActive()) return true;
    // Only re-open when the browser can actually honour facingMode (multiple cameras); a desktop
    // webcam keeps the current stream.
    this.facingMode.set(mode);
    if (this.devices().length < 2 || !this.isActive()) return this.isActive();
    return this.start({ facingMode: mode });
  }

  /** Grabs the current video frame into a JPEG using an offscreen canvas. */
  async captureFrame(video: HTMLVideoElement, quality = 0.9, maxWidth = Number.POSITIVE_INFINITY): Promise<CapturedFrame> {
    if (!this.isActive() || !video.videoWidth || !video.videoHeight) {
      throw new Error('The camera is not ready yet.');
    }
    const canvas = document.createElement('canvas');
    const scale = Math.min(1, maxWidth / video.videoWidth);
    canvas.width = Math.round(video.videoWidth * scale);
    canvas.height = Math.round(video.videoHeight * scale);
    const ctx = canvas.getContext('2d');
    if (!ctx) throw new Error('Canvas is not supported.');
    ctx.drawImage(video, 0, 0, canvas.width, canvas.height);
    const blob = await new Promise<Blob>((resolve, reject) =>
      canvas.toBlob((b) => (b ? resolve(b) : reject(new Error('Frame encoding failed.'))), 'image/jpeg', quality),
    );
    return { blob, dataUrl: canvas.toDataURL('image/jpeg', 0.8), width: canvas.width, height: canvas.height };
  }

  /** A small grayscale copy of the current picture for automatic capture. Null when there is no picture to read. */
  sampleFrame(video: HTMLVideoElement, width = 160): FrameSample | null {
    if (!this.isActive() || !video.videoWidth || !video.videoHeight) return null;
    const canvas = (this.sampler ??= document.createElement('canvas'));
    canvas.width = width;
    canvas.height = Math.max(1, Math.round((width * video.videoHeight) / video.videoWidth));
    const ctx = canvas.getContext('2d', { willReadFrequently: true });
    if (!ctx) return null;
    ctx.drawImage(video, 0, 0, canvas.width, canvas.height);
    const rgba = ctx.getImageData?.(0, 0, canvas.width, canvas.height)?.data;
    if (!rgba) return null;
    const data = new Uint8ClampedArray(canvas.width * canvas.height);
    for (let i = 0; i < data.length; i++) data[i] = 0.299 * rgba[i * 4] + 0.587 * rgba[i * 4 + 1] + 0.114 * rgba[i * 4 + 2];
    return { data, width: canvas.width, height: canvas.height };
  }

  stop(): void {
    this.stopTracks();
    if (this.status() === 'active' || this.status() === 'requesting') this.status.set('idle');
  }

  ngOnDestroy(): void {
    this.stop();
    if (typeof window !== 'undefined') {
      window.removeEventListener('pagehide', this.onPageHide);
      window.removeEventListener('beforeunload', this.onPageHide);
      navigator.mediaDevices?.removeEventListener?.('devicechange', this.onDeviceChange);
    }
  }

  private stopTracks(): void {
    this.stream()?.getTracks().forEach((t) => t.stop());
    this.stream.set(null);
  }

  private async refreshDevices(): Promise<void> {
    try {
      const all = await navigator.mediaDevices.enumerateDevices();
      this.devices.set(
        all
          .filter((d) => d.kind === 'videoinput')
          .map((d, i) => ({ deviceId: d.deviceId, label: d.label || `Camera ${i + 1}` })),
      );
    } catch {
      this.devices.set([]);
    }
  }

  private async handleDeviceChange(): Promise<void> {
    await this.refreshDevices();
    this.deviceChanges.update((n) => n + 1);
    const active = this.activeDeviceId();
    if (this.isActive() && active && !this.devices().some((d) => d.deviceId === active)) {
      this.stopTracks();
      this.fail('unavailable', 'The active camera was disconnected. Select another camera to continue.');
    }
  }

  private handleError(e: unknown): void {
    const name = (e as { name?: string })?.name ?? '';
    switch (name) {
      case 'NotAllowedError':
      case 'SecurityError':
        this.fail('denied', 'Camera permission was denied. Allow camera access in the browser address bar, then try again.');
        break;
      case 'NotFoundError':
      case 'OverconstrainedError':
        this.fail('unavailable', 'No suitable camera was found. Connect a camera and try again.');
        break;
      case 'NotReadableError':
      case 'AbortError':
        this.fail('in-use', 'The camera is in use by another application. Close it and try again.');
        break;
      default:
        this.fail('error', `The camera could not be started${name ? ` (${name})` : ''}.`);
    }
  }

  private fail(status: CameraStatus, message: string): void {
    this.status.set(status);
    this.error.set(message);
  }
}
