import { Routes } from '@angular/router';
import { businessGuard, signedInGuard } from './core/guards';
import { BusinessPicker } from './pages/business-picker';
import { Home } from './pages/home';
import { Placeholder } from './pages/placeholder';
import { SignIn } from './pages/sign-in';
import { Shell } from './shell/shell';

// Feature screens load on first use, so sign-in and the shell stay small.
const itemEditor = () => import('./pages/catalog/item-editor').then((m) => m.ItemEditor);
const groupEditor = () => import('./pages/catalog/group-editor').then((m) => m.GroupEditor);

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
          {
            path: 'menus',
            loadComponent: () => import('./pages/menus/menu-list').then((m) => m.MenuList),
          },
          {
            path: 'menus/:menuId',
            loadComponent: () => import('./pages/menus/menu-editor').then((m) => m.MenuEditor),
          },
          {
            path: 'catalog',
            loadComponent: () => import('./pages/catalog/catalog-list').then((m) => m.CatalogList),
          },
          { path: 'catalog/new', loadComponent: itemEditor },
          { path: 'catalog/:itemId', loadComponent: itemEditor },
          {
            path: 'modifier-groups',
            loadComponent: () => import('./pages/catalog/group-list').then((m) => m.GroupList),
          },
          { path: 'modifier-groups/new', loadComponent: groupEditor },
          { path: 'modifier-groups/:groupId', loadComponent: groupEditor },
          { path: 'locations', component: Placeholder, data: { titleKey: 'nav.locations' } },
        ],
      },
    ],
  },
  { path: '**', redirectTo: '' },
];
