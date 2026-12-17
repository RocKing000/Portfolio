import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { AdminApiService } from '../../core/api/api.services';
import { AuthStore } from '../../core/auth/auth.store';
import { ApiError, PendingOriginal, PendingOriginalsList } from '../../core/models/api.models';

/** Undecided cases that still hold images, so that none is deleted unnoticed. The API decides; this shows and asks. */
@Component({
  selector: 'app-pending-originals',
  imports: [DatePipe, FormsModule, RouterLink],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <section class="card" data-testid="pending-originals">
      <div class="card-header">
        <h2>Undecided cases holding images</h2>
        @if (list(); as l) { <span class="muted">deleted {{ l.retentionDays }} days after the last activity</span> }
      </div>
      <div class="card-body">
        @if (error()) { <div class="alert alert-danger" role="alert">{{ error() }}</div> }
        @if (list(); as l) {
          @if (!l.deletionActive) {
            <p class="muted" data-testid="pending-deletion-off">Scheduled deletion is not active here, so nothing is deleted on these dates.</p>
          }
          <table class="table">
            <thead><tr><th>Reference</th><th>Images</th><th>Last activity</th><th>Deletion date</th><th></th></tr></thead>
            <tbody>
              @for (c of l.cases; track c.sessionId) {
                <tr [attr.data-session]="c.sessionId">
                  <td><a class="mono" [routerLink]="['/admin/sessions', c.sessionId]">{{ c.reference }}</a></td>
                  <td>{{ c.liveImages }}</td>
                  <td>{{ c.lastActivityAt | date: 'mediumDate' }}</td>
                  <td>
                    {{ c.deleteAfter | date: 'mediumDate' }}
                    @if (c.overdue) { <strong data-testid="pending-overdue">Overdue</strong> }
                    @else if (c.approachingExpiry) { <strong data-testid="pending-approaching">Within {{ l.warningDays }} days</strong> }
                    @if (c.extendedUntil) { <span class="muted">(extended)</span> }
                  </td>
                  <td>
                    @if (auth.isAdministrator()) {
                      <button type="button" class="btn btn-sm" (click)="open(c)" data-testid="pending-extend">Extend</button>
                    }
                  </td>
                </tr>
                @if (editing() === c.sessionId) {
                  <tr>
                    <td colspan="5">
                      <label class="field">
                        <span>Why must these images be kept longer? <em>(audited; no names or numbers)</em></span>
                        <textarea class="input" rows="2" maxlength="500" [(ngModel)]="justification" name="justification"
                                  data-testid="pending-justification"></textarea>
                      </label>
                      <label class="field">
                        <span>Days from today</span>
                        <input class="input" type="number" min="1" max="30" [(ngModel)]="days" name="days" data-testid="pending-days" />
                      </label>
                      <button type="button" class="btn btn-primary" (click)="extend(c)" [disabled]="busy()" data-testid="pending-confirm">Keep longer</button>
                      <button type="button" class="btn btn-ghost" (click)="editing.set(null)">Cancel</button>
                    </td>
                  </tr>
                }
              } @empty { <tr><td colspan="5" class="muted">No undecided case holds an image.</td></tr> }
            </tbody>
          </table>
        }
      </div>
    </section>
  `,
})
export class PendingOriginalsComponent implements OnInit {
  private readonly api = inject(AdminApiService);
  readonly auth = inject(AuthStore);
  readonly list = signal<PendingOriginalsList | null>(null);
  readonly error = signal<string | null>(null);
  readonly editing = signal<string | null>(null);
  readonly busy = signal(false);
  justification = '';
  days = 14;

  ngOnInit(): void {
    void this.load();
  }

  open(c: PendingOriginal): void {
    this.justification = '';
    this.error.set(null);
    this.editing.set(c.sessionId);
  }

  async load(): Promise<void> {
    try {
      this.list.set(await firstValueFrom(this.api.pendingOriginals()));
    } catch (e) {
      this.error.set(e instanceof ApiError ? e.message : 'The list could not be loaded.');
    }
  }

  async extend(c: PendingOriginal): Promise<void> {
    this.busy.set(true);
    this.error.set(null);
    try {
      await firstValueFrom(this.api.extendOriginals(c.sessionId, this.justification.trim(), this.days));
      this.editing.set(null);
      await this.load();
    } catch (e) {
      this.error.set(e instanceof ApiError ? e.message : 'The extension was not saved.');
    } finally {
      this.busy.set(false);
    }
  }
}
