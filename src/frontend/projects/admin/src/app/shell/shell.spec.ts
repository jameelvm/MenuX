import { signal } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import en from '../../../public/i18n/en.json';
import { BusinessStore } from '../core/business';
import { I18n } from '../core/i18n';
import { Shell } from './shell';

describe('Shell business state', () => {
  it.each([
    ['active', null],
    ['suspended', 'This business is suspended.'],
    ['pending_deletion', 'erased after January 25, 2027'],
    ['deleting', "This can't be undone."],
  ])('%s shows %s', async (status, message) => {
    localStorage.clear();
    const deletion = { requestedAt: '2026-12-26T12:00:00Z', eraseAfter: '2027-01-25T12:00:00Z' };
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: BusinessStore,
          useValue: {
            hasCurrent: signal(true),
            current: signal({ id: 'b1', displayName: 'Nour', status, deletion }),
          },
        },
      ],
    });
    const init = TestBed.inject(I18n).init();
    TestBed.inject(HttpTestingController).expectOne('/i18n/en.json').flush(en);
    await init;
    const fixture = TestBed.createComponent(Shell);
    fixture.detectChanges();
    const notice = (fixture.nativeElement as HTMLElement).querySelector('.business-state');
    if (message) {
      expect(notice?.textContent).toContain(message);
    } else {
      expect(notice).toBeNull();
    }
  });
});
