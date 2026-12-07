import { Routes } from '@angular/router';
import { businessGuard, signedInGuard } from './core/guards';
import { BusinessPicker } from './pages/business-picker';
import { CatalogList } from './pages/catalog/catalog-list';
import { GroupEditor } from './pages/catalog/group-editor';
import { GroupList } from './pages/catalog/group-list';
import { ItemEditor } from './pages/catalog/item-editor';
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
          // Menu editor: next week-4 slice.
          { path: 'menus', component: Placeholder, data: { titleKey: 'nav.menus' } },
          { path: 'catalog', component: CatalogList },
          { path: 'catalog/new', component: ItemEditor },
          { path: 'catalog/:itemId', component: ItemEditor },
          { path: 'modifier-groups', component: GroupList },
          { path: 'modifier-groups/new', component: GroupEditor },
          { path: 'modifier-groups/:groupId', component: GroupEditor },
          { path: 'locations', component: Placeholder, data: { titleKey: 'nav.locations' } },
        ],
      },
    ],
  },
  { path: '**', redirectTo: '' },
];
