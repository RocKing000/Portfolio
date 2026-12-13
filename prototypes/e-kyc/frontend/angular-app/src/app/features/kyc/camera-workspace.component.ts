import {
  AfterViewInit,
  ChangeDetectionStrategy,
  Component,
  ElementRef,
  OnDestroy,
  computed,
  effect,
  inject,
  viewChild,
} from '@angular/core';
import { PHASE_LABELS } from '../../core/camera/auto-capture';
import { KycJourneyController } from '../../core/camera/kyc-journey.controller';
import { SettingsStore } from '../../core/services/app-state.services';
import { IconComponent } from '../../shared/components/icon.component';

const SELFIE_STATES = new Set(['SELFIE_PREPARATION', 'SELFIE_CAPTURE']);

/**
 * The persistent camera stage. It is mounted once for the whole journey: only overlays,
 * guidance, capture mode and processing veils change between stations.
 */
@Component({
  selector: 'app-camera-workspace',
  imports: [IconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './camera-workspace.component.html',
  styleUrl: './camera-workspace.component.scss',
})
export class CameraWorkspaceComponent implements AfterViewInit, OnDestroy {
  readonly ctrl = inject(KycJourneyController);
  readonly camera = this.ctrl.camera;
  private readonly settings = inject(SettingsStore);
  private readonly videoRef = viewChild.required<ElementRef<HTMLVideoElement>>('video');

  readonly state = this.ctrl.state;
  readonly guidance = this.ctrl.guidance;
  readonly preview = this.ctrl.preview;
  readonly mirror = computed(
    () => this.settings.settings().mirrorSelfiePreview && this.camera.facingMode() === 'user' && SELFIE_STATES.has(this.state()),
  );
  readonly overlay = computed(() => (this.preview() ? 'none' : this.guidance().overlay));
  readonly showVideo = computed(() => this.camera.isActive() && !this.preview());
  readonly isPreparing = computed(() => this.state() === 'DOCUMENT_CAPTURE_PREPARATION' || this.state() === 'SELFIE_PREPARATION');
  readonly autoLiveness = computed(() => this.ctrl.livenessEnabled() && this.state() === 'SELFIE_CAPTURE');
  /** What a screen reader is told about the selfie check: the current instruction, then the final outcome. */
  readonly announcement = computed(() => (this.autoLiveness() && this.ctrl.livenessView()?.instruction) || this.ctrl.livenessOutcome());
  readonly hintAnnouncement = computed(() => (this.autoLiveness() && this.ctrl.livenessView()?.hint) || '');
  readonly phaseLabel = computed(() => PHASE_LABELS[this.ctrl.auto().phase]);
  readonly captureLabel = computed(() => {
    const t = this.ctrl.store.usesRequirements() ? this.ctrl.store.captureTarget() : null;
    if (t && this.state() === 'DOCUMENT_FRONT_CAPTURE') return `Capture ${t.side.label.toLowerCase()}`;
    switch (this.state()) {
      case 'DOCUMENT_FRONT_CAPTURE': return 'Capture front';
      case 'DOCUMENT_BACK_CAPTURE': return 'Capture back';
      case 'SELFIE_CAPTURE': return 'Take selfie';
      default: return 'Capture';
    }
  });
  readonly sideTag = computed(() => {
    const s = this.state();
    const t = this.ctrl.store.usesRequirements() ? this.ctrl.store.captureTarget() : null;
    if (t && s.startsWith('DOCUMENT_FRONT')) return `${t.item.name} - ${t.side.label}`.toUpperCase();
    if (s.startsWith('DOCUMENT_FRONT')) return 'FRONT SIDE';
    if (s.startsWith('DOCUMENT_BACK')) return 'BACK SIDE';
    if (s.startsWith('SELFIE')) return 'SELFIE';
    return null;
  });

  constructor() {
    effect(() => {
      const video = this.videoRef().nativeElement;
      const stream = this.camera.stream();
      if (video.srcObject !== stream) {
        video.srcObject = stream;
        if (stream) void video.play().catch(() => undefined);
      }
    });
  }

  ngAfterViewInit(): void {
    this.ctrl.setVideoElement(this.videoRef().nativeElement);
  }

  ngOnDestroy(): void {
    this.ctrl.setVideoElement(null);
  }

  onDeviceChange(event: Event): void {
    void this.ctrl.switchCamera((event.target as HTMLSelectElement).value);
  }
}
