import { Routes } from '@angular/router';
import { businessGuard, signedInGuard, superAdminGuard } from './core/guards';
import { BusinessPicker } from './pages/business-picker';
import { Home } from './pages/home';
import { SignIn } from './pages/sign-in';
import { Shell } from './shell/shell';

// Feature screens load on first use, so sign-in and the shell stay small.
const itemEditor = () => import('./pages/catalog/item-editor').then((m) => m.ItemEditor);
const locationEditor = () =>
  import('./pages/locations/location-editor').then((m) => m.LocationEditor);
const groupEditor = () => import('./pages/catalog/group-editor').then((m) => m.GroupEditor);

export const routes: Routes = [
  { path: 'signin', component: SignIn },
  {
    // Outside the sign-in guard: an invited person may not have an account yet.
    path: 'invitation',
    loadComponent: () => import('./pages/staff/accept-invitation').then((m) => m.AcceptInvitation),
  },
  {
    // Super Admin pages have their own frame. The inner guard needs the session that the outer one loads.
    path: 'platform',
    canActivate: [signedInGuard],
    loadComponent: () => import('./shell/super-admin-shell').then((m) => m.SuperAdminShell),
    children: [
      {
        path: '',
        canActivate: [superAdminGuard],
        children: [
          { path: '', pathMatch: 'full', redirectTo: 'businesses' },
          {
            path: 'businesses',
            loadComponent: () =>
              import('./pages/platform/business-list').then((m) => m.BusinessList),
          },
          {
            path: 'businesses/:businessId',
            loadComponent: () =>
              import('./pages/platform/business-detail').then((m) => m.BusinessDetail),
          },
          {
            path: 'deletions',
            loadComponent: () =>
              import('./pages/platform/deletion-list').then((m) => m.DeletionList),
          },
          {
            path: 'deletions/:businessId',
            loadComponent: () =>
              import('./pages/platform/deletion-detail').then((m) => m.DeletionDetail),
          },
          {
            path: 'version-cleanup',
            loadComponent: () =>
              import('./pages/platform/version-cleanup').then((m) => m.VersionCleanup),
          },
        ],
      },
    ],
  },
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
          {
            path: 'locations',
            loadComponent: () =>
              import('./pages/locations/location-list').then((m) => m.LocationList),
          },
          { path: 'locations/new', loadComponent: locationEditor },
          { path: 'locations/:locationId', loadComponent: locationEditor },
          {
            path: 'locations/:locationId/qr-codes',
            loadComponent: () => import('./pages/qr-codes/qr-codes').then((m) => m.QrCodes),
          },
          {
            path: 'staff',
            loadComponent: () => import('./pages/staff/staff').then((m) => m.Staff),
          },
          {
            path: 'export-data',
            loadComponent: () => import('./pages/business/export-data').then((m) => m.ExportData),
          },
          {
            path: 'delete-business',
            loadComponent: () =>
              import('./pages/business/delete-business').then((m) => m.DeleteBusiness),
          },
        ],
      },
    ],
  },
  { path: '**', redirectTo: '' },
];
