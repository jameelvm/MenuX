import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { BusinessStore } from './business';
import { Session } from './session';

/** Signed-in users only; everyone else goes to the sign-in page, which explains why. */
export const signedInGuard: CanActivateFn = async (_route, state) => {
  const router = inject(Router);
  return (await inject(Session).load()) === 'signed-in'
    ? true
    : router.createUrlTree(['/signin'], { queryParams: { returnUrl: state.url } });
};

/** Super Admin screens (D8-7). Only for a tidy address bar: the API answers everybody else with 404. */
export const superAdminGuard: CanActivateFn = () =>
  inject(Session).me()?.superAdmin === true || inject(Router).createUrlTree(['/home']);

/** Screens that work on a business need one selected; otherwise the business picker. */
export const businessGuard: CanActivateFn = async () => {
  const router = inject(Router);
  return (await inject(BusinessStore).ensureSelected())
    ? true
    : router.createUrlTree(['/businesses']);
};
