import { HttpContext, HttpContextToken } from '@angular/common/http';

/** Set on calls that must not carry the selected business: the user's own data and business creation. */
export const WITHOUT_BUSINESS = new HttpContextToken<boolean>(() => false);

export const withoutBusiness = (): HttpContext => new HttpContext().set(WITHOUT_BUSINESS, true);
