import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { AuthStore } from '../../core/auth/auth.store';
import { ApiError } from '../../core/models/api.models';
import { IconComponent } from '../../shared/components/icon.component';

@Component({
  selector: 'app-admin-login-page',
  imports: [ReactiveFormsModule, IconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <main class="wrap">
      <form class="card login" [formGroup]="form" (ngSubmit)="submit()" novalidate>
        <div class="head">
          <span class="logo"><app-icon name="shield" [size]="22" /></span>
          <div><h1>Administration</h1><p class="muted">Sign in to manage workflows and monitor sessions.</p></div>
        </div>
        @if (expired) { <div class="alert alert-info">Your session expired. Please sign in again.</div> }
        @if (error()) { <div class="alert alert-danger" role="alert">{{ error() }}</div> }
        <div class="field">
          <label for="userName">User name</label>
          <input id="userName" class="input" formControlName="userName" autocomplete="username" />
        </div>
        <div class="field">
          <label for="password">Password</label>
          <input id="password" class="input" type="password" formControlName="password" autocomplete="current-password" />
          @if (form.controls.password.touched && form.controls.password.invalid) {
            <span class="error">Password must be at least 8 characters.</span>
          }
        </div>
        <button class="btn btn-primary btn-lg" type="submit" [disabled]="busy()">
          @if (busy()) { <span class="spinner"></span> } Sign in
        </button>
        <p class="hint muted">Local development accounts are created on first start. Their generated passwords are in <code>.local/dev-credentials.txt</code>.</p>
      </form>
    </main>
  `,
  styles: `
    .wrap { display: grid; place-items: center; min-height: calc(100vh - 56px); padding: 24px; }
    .login { width: 100%; max-width: 400px; padding: 28px; display: flex; flex-direction: column; gap: 16px; }
    .head { display: flex; gap: 14px; align-items: center; }
    .logo { display: grid; place-items: center; width: 44px; height: 44px; border-radius: 12px; background: var(--c-ink); color: #fff; flex: none; }
    h1 { font-size: 20px; }
    p { margin: 2px 0 0; }
    .hint { font-size: 12px; margin: 0; }
  `,
})
export class AdminLoginPage {
  private readonly auth = inject(AuthStore);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);
  readonly expired = this.route.snapshot.queryParamMap.has('expired');

  readonly form = inject(FormBuilder).nonNullable.group({
    userName: ['', [Validators.required, Validators.minLength(3), Validators.maxLength(64)]],
    password: ['', [Validators.required, Validators.minLength(8), Validators.maxLength(128)]],
  });

  async submit(): Promise<void> {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    this.busy.set(true);
    this.error.set(null);
    try {
      const { userName, password } = this.form.getRawValue();
      await this.auth.login(userName, password);
      await this.router.navigateByUrl(this.route.snapshot.queryParamMap.get('returnUrl') ?? '/admin');
    } catch (e) {
      this.error.set(e instanceof ApiError ? e.message : 'Sign-in failed.');
    } finally {
      this.busy.set(false);
    }
  }
}
