import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { AuthStore } from './auth.store';

/** Requires a signed-in staff user; optional `data.roles` restricts access further. */
export const authGuard: CanActivateFn = (route, state) => {
  const auth = inject(AuthStore);
  const router = inject(Router);
  if (!auth.isAuthenticated()) {
    return router.createUrlTree(['/admin/login'], { queryParams: { returnUrl: state.url } });
  }
  const roles = route.data?.['roles'] as string[] | undefined;
  if (roles?.length && !roles.some((r) => auth.hasRole(r))) {
    return router.createUrlTree([auth.isApproverOnly() ? '/admin/reviews' : '/admin']);
  }
  return true;
};
