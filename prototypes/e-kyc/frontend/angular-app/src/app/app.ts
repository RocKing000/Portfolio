import { ChangeDetectionStrategy, Component } from '@angular/core';
import { RouterOutlet } from '@angular/router';
import { AppHeaderComponent } from './layout/app-header.component';

@Component({
  selector: 'app-root',
  imports: [RouterOutlet, AppHeaderComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="np-banner" role="status" data-testid="non-production-banner">
      NON-PRODUCTION DEMONSTRATION BUILD. Not live KYC. No real document, issuer or biometric verification is performed. Use synthetic data only.
    </div>
    <app-header />
    <router-outlet />
  `,
  styles: [`
    .np-banner { background: #5b2a00; color: #fff; padding: 6px 12px; font-size: 0.85rem; text-align: center; font-weight: 600; }
  `],
})
export class App {}
