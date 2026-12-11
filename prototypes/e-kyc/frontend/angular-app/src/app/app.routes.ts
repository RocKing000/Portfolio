import { Routes } from '@angular/router';
import { ROLE_ADMINISTRATOR } from './core/auth/auth.store';
import { authGuard } from './core/auth/auth.guard';

export const routes: Routes = [
  {
    path: '',
    title: 'E-KYC · Identity verification',
    loadComponent: () => import('./features/kyc/kyc-journey.page').then((m) => m.KycJourneyPage),
  },
  {
    path: 'admin/login',
    title: 'E-KYC · Sign in',
    loadComponent: () => import('./features/admin/admin-login.page').then((m) => m.AdminLoginPage),
  },
  {
    path: 'admin',
    canActivate: [authGuard],
    loadComponent: () => import('./features/admin/admin-layout.component').then((m) => m.AdminLayoutComponent),
    children: [
      { path: '', title: 'E-KYC · Dashboard', loadComponent: () => import('./features/admin/admin-dashboard.page').then((m) => m.AdminDashboardPage) },
      { path: 'sessions', title: 'E-KYC · Sessions', loadComponent: () => import('./features/admin/admin-sessions.page').then((m) => m.AdminSessionsPage) },
      { path: 'reviews', title: 'E-KYC · Review queue', loadComponent: () => import('./features/admin/admin-review-queue.page').then((m) => m.AdminReviewQueuePage) },
      { path: 'sessions/:id', title: 'E-KYC · Session', loadComponent: () => import('./features/admin/admin-session-detail.page').then((m) => m.AdminSessionDetailPage) },
      { path: 'workflows', title: 'E-KYC · Workflow', loadComponent: () => import('./features/admin/admin-workflow.page').then((m) => m.AdminWorkflowPage) },
      {
        path: 'audit',
        title: 'E-KYC · Audit',
        canActivate: [authGuard],
        data: { roles: [ROLE_ADMINISTRATOR] },
        loadComponent: () => import('./features/admin/admin-audit.page').then((m) => m.AdminAuditPage),
      },
    ],
  },
  { path: '**', redirectTo: '' },
];
