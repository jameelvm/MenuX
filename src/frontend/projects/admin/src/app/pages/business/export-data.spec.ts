import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import en from '../../../../public/i18n/en.json';
import { BusinessStore } from '../../core/business';
import { BusinessDataApi, BusinessExport, DataResult, ExportLink } from '../../core/business-data';
import { I18n } from '../../core/i18n';
import { EXPORT_CHECK_MS, ExportData } from './export-data';

const file = (id: string, status: BusinessExport['status']): BusinessExport => ({
  id,
  status,
  requestedAt: '2026-12-26T10:00:00Z',
  completedAt: status === 'ready' ? '2026-12-26T10:05:00Z' : null,
  expiresAt: status === 'ready' ? '2027-01-02T10:05:00Z' : null,
  sizeBytes: status === 'ready' ? 12_400_000 : null,
});

describe('ExportData', () => {
  let fixture: ComponentFixture<ExportData>;
  let list: DataResult<readonly BusinessExport[]>;
  let reads: number;
  let link: DataResult<ExportLink>;
  let downloads: string[];
  let refreshed: number;

  beforeEach(async () => {
    localStorage.clear();
    reads = refreshed = 0;
    downloads = [];
    list = { kind: 'done', value: [] };
    link = { kind: 'done', value: { url: '/s3/file.zip', expiresAt: '' } };
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: BusinessStore, useValue: { refresh: async () => void refreshed++ } },
        {
          provide: BusinessDataApi,
          useValue: {
            exports: async () => (reads++, list),
            requestExport: async () => ({ kind: 'done', value: file('new', 'pending') }),
            exportLink: async () => link,
            download: (l: ExportLink) => downloads.push(l.url),
          },
        },
      ],
    });
    const init = TestBed.inject(I18n).init();
    TestBed.inject(HttpTestingController).expectOne('/i18n/en.json').flush(en);
    await init;
    vi.useFakeTimers();
  });
  afterEach(() => {
    fixture.destroy();
    vi.useRealTimers();
  });

  async function settle(ms = 0): Promise<void> {
    await vi.advanceTimersByTimeAsync(ms);
    fixture.detectChanges();
  }
  async function open(): Promise<void> {
    fixture = TestBed.createComponent(ExportData);
    fixture.detectChanges();
    await settle();
  }
  const text = () => (fixture.nativeElement as HTMLElement).textContent ?? '';
  const button = (label: string) =>
    [...(fixture.nativeElement as HTMLElement).querySelectorAll('button')].find(
      (b) => b.textContent?.trim() === label,
    );

  it('prepares a file, waits for it and offers the download', async () => {
    await open();
    button('Prepare the file')!.click();
    await settle();
    expect(text()).toContain('Preparing your file');
    expect(button('Prepare the file')).toBeUndefined();

    list = { kind: 'done', value: [file('new', 'ready')] };
    await settle(EXPORT_CHECK_MS);
    expect(text()).toContain('Your file is ready');
    expect(text()).toContain('12.4 MB');
    const before = reads;
    await settle(EXPORT_CHECK_MS * 3);
    expect(reads).toBe(before); // no more checks once it is ready

    button('Download')!.click();
    await settle();
    expect(downloads).toEqual(['/s3/file.zip']);
  });

  it('keeps waiting when one check fails, and stops when the page is left', async () => {
    list = { kind: 'done', value: [file('e1', 'running')] };
    await open();
    list = { kind: 'failed' };
    await settle(EXPORT_CHECK_MS);
    expect(text()).toContain('Preparing your file');
    await settle(EXPORT_CHECK_MS);
    expect(reads).toBe(3);
    fixture.destroy();
    await vi.advanceTimersByTimeAsync(EXPORT_CHECK_MS * 3);
    expect(reads).toBe(3);
  });

  it('keeps an earlier file available when a newer export failed', async () => {
    list = { kind: 'done', value: [file('e2', 'failed'), file('e1', 'ready')] };
    await open();
    expect(text()).toContain("The file couldn't be prepared");
    expect(button('Download')).toBeDefined();
    expect(button('Prepare a new file')).toBeDefined();
  });

  it('offers a new file when the old one was deleted meanwhile', async () => {
    list = { kind: 'done', value: [file('e1', 'ready')] };
    await open();
    link = { kind: 'gone' };
    list = { kind: 'done', value: [file('e1', 'expired')] };
    button('Download')!.click();
    await settle();
    expect(text()).toContain('This file was deleted');
    expect(downloads).toEqual([]);
    expect(button('Prepare the file')).toBeDefined();
  });

  it('tells someone who is not the owner, without any button', async () => {
    list = { kind: 'forbidden' };
    await open();
    expect(text()).toContain('Only an owner of the whole business');
    expect((fixture.nativeElement as HTMLElement).querySelector('button')).toBeNull();
  });

  it('says that erasing has started and reads the business again', async () => {
    list = { kind: 'erasing' };
    await open();
    expect(text()).toContain('being erased');
    expect(refreshed).toBe(1);
  });

  it('can be retried when loading fails', async () => {
    list = { kind: 'failed' };
    await open();
    expect(text()).toContain("couldn't be loaded");
    list = { kind: 'done', value: [] };
    button('Try again')!.click();
    await settle();
    expect(button('Prepare the file')).toBeDefined();
  });
});
