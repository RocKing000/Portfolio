import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, computed, inject } from '@angular/core';
import { KycJourneyController } from '../../core/camera/kyc-journey.controller';
import { SettingsStore } from '../../core/services/app-state.services';
import { MetroNavigatorComponent } from '../../shared/components/metro-navigator.component';
import { CameraWorkspaceComponent } from './camera-workspace.component';
import { CurrentStepPanelComponent } from './current-step-panel.component';
import { ProcessingPanelComponent } from './processing-panel.component';
import { RequirementChecklistComponent } from './requirement-checklist.component';
import { ResultPanelComponent } from './result-panel.component';

/**
 * The single persistent KYC screen: metro navigator + camera workspace + side panels.
 * The journey controller is scoped to this page.
 */
@Component({
  selector: 'app-kyc-journey-page',
  imports: [MetroNavigatorComponent, CameraWorkspaceComponent, CurrentStepPanelComponent, ProcessingPanelComponent, ResultPanelComponent, RequirementChecklistComponent, DatePipe],
  providers: [KycJourneyController],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="demo-banner" role="note">
      Demo build, document text is read locally but <strong>not verified</strong> with the issuer; no face-matching model is approved, so <strong>no face match is made</strong> and any liveness result is <strong>not an identity verification</strong>. No real identity verification takes place.
    </div>
    <main class="journey">
      <section class="card navigator" aria-label="Journey navigator">
        <app-metro-navigator [stations]="store.stations()" [lineLabel]="lineLabel()" />
        <div class="progress" aria-hidden="true"><span [style.width.%]="store.session()?.progressPercent ?? 0"></span></div>
      </section>

      <div class="grid">
        <app-camera-workspace />
        <aside class="side">
          @if (store.result(); as result) {
            <app-result-panel [result]="result" />
          } @else {
            @if (store.usesRequirements()) { <app-requirement-checklist /> }
            <app-current-step-panel />
            <app-processing-panel />
          }
        </aside>
      </div>

      @if (settings.settings().showEventLog && store.events().length) {
        <section class="card events">
          <div class="card-header"><h3>Workflow events</h3><span class="muted">{{ store.events().length }} events</span></div>
          <ol>
            @for (e of store.events(); track e.id) {
              <li><span class="mono t">{{ e.occurredAt | date: 'HH:mm:ss' }}</span><code>{{ e.eventType }}</code><span class="muted">{{ e.message }}</span></li>
            }
          </ol>
        </section>
      }
    </main>
  `,
  styles: `
    .demo-banner { padding: 6px 20px; font-size: 12.5px; text-align: center; background: var(--c-warning-50); color: #92400e; border-bottom: 1px solid #fcd9a5; }
    .journey { max-width: 1480px; margin: 0 auto; padding: 18px 20px 28px; display: flex; flex-direction: column; gap: 16px; }
    .navigator { padding: 16px 18px 10px; }
    .progress { height: 3px; margin-top: 10px; border-radius: 3px; background: var(--c-border); overflow: hidden; }
    .progress span { display: block; height: 100%; background: linear-gradient(90deg, var(--c-success), var(--c-primary)); transition: width .6s ease; }
    .grid { display: grid; grid-template-columns: minmax(0, 1fr) 380px; gap: 16px; align-items: start; }
    .side { display: flex; flex-direction: column; gap: 16px; }
    .events ol { list-style: none; margin: 0; padding: 8px 16px 14px; max-height: 260px; overflow: auto; font-size: 12.5px; }
    .events li { display: grid; grid-template-columns: 70px 220px 1fr; gap: 10px; padding: 3px 0; }
    .events code { color: var(--c-primary-600); }
    @media (max-width: 1080px) { .grid { grid-template-columns: 1fr; } }
  `,
})
export class KycJourneyPage implements OnInit {
  private readonly ctrl = inject(KycJourneyController);
  readonly store = this.ctrl.store;
  readonly settings = inject(SettingsStore);

  readonly lineLabel = computed(() => {
    const v = this.store.session()?.workflowVersion ?? this.store.workflow()?.versionNumber;
    return v ? `KYC line · v${v}` : 'KYC line';
  });

  ngOnInit(): void {
    void this.ctrl.resume();
  }
}
