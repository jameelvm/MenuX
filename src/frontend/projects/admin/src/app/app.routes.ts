import { Routes } from '@angular/router';
import { businessGuard, signedInGuard } from './core/guards';
import { BusinessPicker } from './pages/business-picker';
import { Home } from './pages/home';
import { Placeholder } from './pages/placeholder';
import { SignIn } from './pages/sign-in';
import { Shell } from './shell/shell';

export const routes: Routes = [
  { path: 'signin', component: SignIn },
  {
    path: '',
    component: Shell,
    canActivate: [signedInGuard],
    children: [
      { path: 'businesses', component: BusinessPicker },
      {
        path: '',
        canActivate: [businessGuard],
        children: [
          { path: '', pathMatch: 'full', redirectTo: 'home' },
          { path: 'home', component: Home },
          // Built in the next week-4 slices (catalog and modifier-group screens; menu editor).
          { path: 'menus', component: Placeholder, data: { titleKey: 'nav.menus', wide: true } },
          {
            path: 'catalog',
            component: Placeholder,
            data: { titleKey: 'nav.catalog', wide: true },
          },
          {
            path: 'modifier-groups',
            component: Placeholder,
            data: { titleKey: 'nav.modifierGroups', wide: true },
          },
          { path: 'locations', component: Placeholder, data: { titleKey: 'nav.locations' } },
        ],
      },
    ],
  },
  { path: '**', redirectTo: '' },
];
