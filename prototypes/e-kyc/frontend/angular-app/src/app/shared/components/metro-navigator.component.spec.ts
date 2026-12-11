import { ComponentFixture, TestBed } from '@angular/core/testing';
import { StationKey, StationStatus } from '../../core/models/api.models';
import { MetroNavigatorComponent, MetroStation, segmentState } from './metro-navigator.component';

const KEYS: StationKey[] = [
  'SESSION_INITIALIZATION',
  'DOCUMENT_CAPTURE',
  'DOCUMENT_VERIFICATION',
  'SELFIE_CAPTURE',
  'BIOMETRIC_VERIFICATION',
  'VERIFICATION_RESULT',
];

function line(...statuses: StationStatus[]): MetroStation[] {
  return KEYS.map((key, i) => ({
    key,
    sequence: i + 1,
    title: key.replace('_', ' '),
    status: statuses[i] ?? 'PENDING',
    isEnabled: statuses[i] !== 'SKIPPED',
  }));
}

describe('segmentState', () => {
  it('colours a track segment from the status of both ends', () => {
    const s = line('COMPLETED', 'COMPLETED', 'ACTIVE', 'PENDING', 'PENDING', 'PENDING');
    expect(s.map((_, i) => segmentState(s, i))).toEqual(['done', 'arriving', 'idle', 'idle', 'idle', 'idle']);
  });

  it('marks segments into failed / manual-review stations', () => {
    expect(segmentState(line('COMPLETED', 'FAILED'), 0)).toBe('failed');
    expect(segmentState(line('COMPLETED', 'MANUAL_REVIEW'), 0)).toBe('review');
    // A manual-review station still lets the line continue.
    expect(segmentState(line('COMPLETED', 'MANUAL_REVIEW', 'COMPLETED'), 1)).toBe('done');
  });

  it('treats skipped stations as passed', () => {
    const s = line('COMPLETED', 'COMPLETED', 'COMPLETED', 'SKIPPED', 'SKIPPED', 'ACTIVE');
    expect(segmentState(s, 2)).toBe('done');
    expect(segmentState(s, 4)).toBe('arriving');
  });
});

describe('MetroNavigatorComponent', () => {
  let fixture: ComponentFixture<MetroNavigatorComponent>;
  let el: HTMLElement;

  function render(stations: MetroStation[], extra: Partial<{ selectable: boolean; lineLabel: string; selectedKey: StationKey }> = {}) {
    fixture.componentRef.setInput('stations', stations);
    for (const [k, v] of Object.entries(extra)) fixture.componentRef.setInput(k, v);
    fixture.detectChanges();
  }

  beforeEach(() => {
    fixture = TestBed.createComponent(MetroNavigatorComponent);
    el = fixture.nativeElement as HTMLElement;
  });

  it('renders all six stations in order with their status', () => {
    render(line('COMPLETED', 'ACTIVE'));
    const stations = [...el.querySelectorAll('li.station')];
    expect(stations.map((s) => s.getAttribute('data-testid'))).toEqual(KEYS.map((k) => `station-${k}`));
    expect(stations.map((s) => s.getAttribute('data-status'))).toEqual(['COMPLETED', 'ACTIVE', 'PENDING', 'PENDING', 'PENDING', 'PENDING']);
    expect(el.querySelectorAll('.segment').length).toBe(5);
    expect(stations[0].classList).toContain('terminus');
    expect(stations[5].classList).toContain('terminus');
  });

  it('marks only the active station as the current step and labels statuses for screen readers', () => {
    render(line('COMPLETED', 'COMPLETED', 'MANUAL_REVIEW', 'ACTIVE'));
    const current = el.querySelectorAll('[aria-current="step"]');
    expect(current.length).toBe(1);
    expect(current[0].getAttribute('data-testid')).toBe('station-SELFIE_CAPTURE');
    const node = el.querySelector('[data-testid="station-DOCUMENT_VERIFICATION"] button.node')!;
    expect(node.getAttribute('aria-label')).toBe('3. DOCUMENT VERIFICATION: Manual review');
    expect(el.querySelector('[data-testid="station-DOCUMENT_VERIFICATION"] .glyph')?.textContent).toBe('!');
  });

  it('updates when the backend state changes', () => {
    render(line('COMPLETED', 'ACTIVE'));
    render(line('COMPLETED', 'COMPLETED', 'FAILED'));
    expect(el.querySelector('[data-testid="station-DOCUMENT_VERIFICATION"]')?.getAttribute('data-status')).toBe('FAILED');
    expect(el.querySelector('[data-testid="station-DOCUMENT_CAPTURE"] .segment')?.getAttribute('data-segment')).toBe('failed');
  });

  it('is read-only by default (journey view) and selectable in the workflow designer', () => {
    render(line());
    expect((el.querySelector('button.node') as HTMLButtonElement).disabled).toBe(true);

    const picked: StationKey[] = [];
    fixture.componentInstance.stationSelected.subscribe((k) => picked.push(k));
    render(line(), { selectable: true, selectedKey: 'SELFIE_CAPTURE' });
    const buttons = el.querySelectorAll<HTMLButtonElement>('button.node');
    buttons[1].click();
    expect(picked).toEqual(['DOCUMENT_CAPTURE']);
    expect(el.querySelector('.station.selected')?.getAttribute('data-testid')).toBe('station-SELFIE_CAPTURE');
  });

  it('shows the workflow line label when provided', () => {
    render(line(), { lineLabel: 'KYC line · v3' });
    expect(el.querySelector('.line-badge')?.textContent).toContain('KYC line · v3');
  });
});
