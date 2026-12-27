import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import en from '../../../../public/i18n/en.json';
import { I18n } from '../../core/i18n';
import { LocationsApi } from '../../core/locations';
import { QrCode, QrCodesApi, QrImageResult, QrResult } from '../../core/qr-codes';
import { stubDialogs } from '../../shared/dialog-testing';
import { QrCodes } from './qr-codes';
import { QrSheet, QrSheetContent } from './qr-sheet';

const code = (name: string, over: Partial<QrCode> = {}): QrCode => ({
  code: `code-${name}`,
  locationId: 'l1',
  name,
  status: 'ACTIVE',
  url: `https://menux.example.com/q/code-${name}`,
  createdAt: '2026-12-22T10:00:00Z',
  revokedAt: null,
  ...over,
});

describe('QrCodes', () => {
  let fixture: ComponentFixture<QrCodes>;
  let listed: QrCode[] | null;
  let location: object | null;
  let creates: { name: string; key: string }[];
  let createResults: QrResult[];
  let revokes: string[];
  let revokeResult: QrResult;
  let images: string[];
  let imageResult: QrImageResult;
  let sheets: QrSheetContent[];
  let sheetFails: boolean;

  beforeEach(async () => {
    stubDialogs();
    localStorage.clear();
    listed = [code('Door')];
    location = { id: 'l1', slug: 'downtown', name: 'Downtown', status: 'active' };
    creates = [];
    createResults = [];
    revokes = [];
    revokeResult = { kind: 'forbidden' };
    images = [];
    imageResult = { kind: 'done', value: new Blob(['x']) };
    sheets = [];
    sheetFails = false;
    URL.createObjectURL = () => 'blob:qr';
    URL.revokeObjectURL = () => undefined;
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: LocationsApi, useValue: { get: () => Promise.resolve(location) } },
        {
          provide: QrSheet,
          useValue: {
            pdf: (content: QrSheetContent) => {
              sheets.push(content);
              return sheetFails ? Promise.reject(new Error('x')) : Promise.resolve(new Blob(['p']));
            },
          },
        },
        {
          provide: QrCodesApi,
          useValue: {
            list: () => (listed ? Promise.resolve(listed) : Promise.reject(new Error('down'))),
            create: (_: string, name: string, key: string) => {
              creates.push({ name, key });
              return Promise.resolve(createResults.shift());
            },
            revoke: (c: string) => {
              revokes.push(c);
              return Promise.resolve(revokeResult);
            },
            image: (c: string, format: string) => {
              images.push(`${c} ${format}`);
              return Promise.resolve(imageResult);
            },
          },
        },
      ],
    });
    const init = TestBed.inject(I18n).init();
    TestBed.inject(HttpTestingController).expectOne('/i18n/en.json').flush(en);
    await init;
  });

  async function settle(): Promise<void> {
    await new Promise((done) => setTimeout(done)); // lets every resolved API promise run
    fixture.detectChanges();
  }

  async function show(): Promise<void> {
    fixture = TestBed.createComponent(QrCodes);
    fixture.componentRef.setInput('locationId', 'l1');
    fixture.detectChanges();
    await settle();
  }

  const root = (): HTMLElement => fixture.nativeElement as HTMLElement;
  const text = (): string => root().textContent!.replace(/\s+/g, ' ');
  const openDialog = (): HTMLElement | null => root().querySelector('dialog[open]');

  async function press(label: string, within: HTMLElement = root()): Promise<void> {
    const button = [...within.querySelectorAll('button')].find(
      (b) => b.textContent!.replace(/^\s*\+/, '').trim() === label,
    );
    expect(button, label).toBeDefined();
    button!.click();
    fixture.detectChanges();
    await settle();
  }

  async function createNamed(name: string): Promise<void> {
    if (!openDialog()) {
      await press('New QR code');
    }
    const input = root().querySelector<HTMLInputElement>('#qr-name')!;
    input.value = name;
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    root().querySelector('dialog[open] form')!.dispatchEvent(new Event('submit'));
    await settle();
  }

  it('lists active codes with their address, and revoked ones in their own group', async () => {
    listed = [code('Door'), code('Old', { status: 'REVOKED', revokedAt: '2026-12-22T11:00:00Z' })];
    await show();
    const active = [...root().querySelectorAll('.item-list')][0].textContent!;
    expect(active).toContain('Door');
    expect(active).toContain('https://menux.example.com/q/code-Door');
    expect(active).not.toContain('Old');
    const group = root().querySelector<HTMLDetailsElement>('details')!;
    expect(group.open).toBe(false);
    expect(group.textContent).toContain('Revoked codes (1)');
    expect(group.querySelector('button')).toBeNull();
    expect(text()).not.toContain('Test address');
  });

  it('warns about codes that only this computer can open', async () => {
    listed = [code('Door', { url: 'http://localhost:4300/q/x' })];
    await show();
    expect(text()).toContain('Test address');
  });

  it('shows the empty, inactive, not-found and failed states', async () => {
    listed = [];
    location = { ...location, status: 'inactive' };
    await show();
    expect(text()).toContain('No QR codes yet');
    expect(text()).toContain('This location is deactivated');

    location = null;
    await show();
    expect(text()).toContain('Location not found');

    location = { id: 'l1', slug: 'downtown', name: 'Downtown', status: 'active' };
    listed = null;
    await show();
    expect(root().querySelector('[role=alert]')).not.toBeNull();
    listed = [code('Door')];
    await press('Try again');
    expect(text()).toContain('Door');
  });

  it('creates a code and puts it first', async () => {
    await show();
    createResults = [{ kind: 'done', value: code('Window') }];
    await createNamed('  Window ');
    expect(creates.map((c) => c.name)).toEqual(['Window']);
    expect(openDialog()).toBeNull();
    const names = [...root().querySelectorAll('.qr-row h2')].map((h) => h.textContent!.trim());
    expect(names).toEqual(['Window', 'Door']);
  });

  it('sends nothing for an invalid name', async () => {
    await show();
    await createNamed('  ');
    expect(creates).toEqual([]);
    expect(openDialog()!.textContent).toContain('Enter a name.');
  });

  it('repeats an unanswered create with the same key, even after closing the dialog', async () => {
    await show();
    createResults = [
      { kind: 'unknown' },
      { kind: 'done', value: code('Window') },
      { kind: 'done', value: code('Window', { code: 'other' }) },
    ];
    await createNamed('Window');
    expect(openDialog()!.textContent).toContain("it won't create a second code");
    await press('Cancel', openDialog()!);
    await createNamed('Window');
    await createNamed('Window'); // a new, deliberate code
    expect(creates[1].key).toBe(creates[0].key);
    expect(creates[2].key).not.toBe(creates[0].key);
  });

  it('uses a new key when the name changes after a lost answer', async () => {
    await show();
    createResults = [{ kind: 'unknown' }, { kind: 'done', value: code('Bar') }];
    await createNamed('Window');
    await createNamed('Bar');
    expect(creates[1].key).not.toBe(creates[0].key);
  });

  it('explains a refused create and the wait after too many', async () => {
    await show();
    createResults = [{ kind: 'forbidden' }, { kind: 'rate-limited', seconds: 1800 }];
    await createNamed('Window');
    expect(openDialog()!.textContent).toContain("You can't change QR codes here");
    await createNamed('Window');
    expect(openDialog()!.textContent).toContain('about 30 minutes');
  });

  it('revokes only after the confirmation', async () => {
    await show();
    revokeResult = { kind: 'done', value: code('Door', { status: 'REVOKED' }) };
    await press('Revoke');
    expect(openDialog()!.textContent).toContain('This is permanent');
    expect(revokes).toEqual([]);
    await press('Revoke for good', openDialog()!);
    expect(revokes).toEqual(['code-Door']);
    expect(text()).toContain('Revoked codes (1)');
    expect(text()).toContain('no active QR codes');
  });

  it('keeps the code when revoking is refused', async () => {
    await show();
    await press('Revoke');
    await press('Revoke for good', openDialog()!);
    expect(root().querySelector('.notice-error')!.textContent).toContain("You can't change");
    expect(root().querySelector('.qr-row .chip-success')).not.toBeNull();
  });

  it('previews a code and prints the business-facing sheet without its internal name', async () => {
    await show();
    const print = vi.fn();
    window.print = print;
    await press('View and print');
    expect(images).toEqual(['code-Door png']);
    expect(openDialog()!.querySelector('img')!.getAttribute('src')).toBe('blob:qr');
    const sheet = root().querySelector('.qr-sheet')!;
    expect(sheet.textContent).toContain('Downtown');
    expect(sheet.textContent).not.toContain('Door');
    await press('Print', openDialog()!);
    expect(print).toHaveBeenCalledOnce();
    await press('Close', openDialog()!);
    expect(root().querySelector('.qr-sheet')).toBeNull();
  });

  it('downloads every format under a readable name', async () => {
    await show();
    const names: string[] = [];
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (
      this: HTMLAnchorElement,
    ) {
      names.push(this.download);
    });
    await press('View and print');
    await press('Download SVG', openDialog()!);
    await press('Download PNG', openDialog()!);
    await press('Download PDF', openDialog()!);
    expect(names).toEqual(['qr-downtown-Door.svg', 'qr-downtown-Door.png', 'qr-downtown-Door.pdf']);

    // The sheet carries the business and the location, never the code's internal name.
    expect(sheets).toHaveLength(1);
    expect(sheets[0]).toMatchObject({ locationName: 'Downtown', paper: 'a4' });
    expect(JSON.stringify(sheets[0])).not.toContain('Door');
    const paper = openDialog()!.querySelector('select')!;
    paper.value = 'letter';
    paper.dispatchEvent(new Event('change'));
    await press('Download PDF', openDialog()!);
    expect(sheets[1].paper).toBe('letter');

    sheetFails = true;
    await press('Download PDF', openDialog()!);
    click.mockRestore();
    expect(names).toHaveLength(4);
    expect(openDialog()!.querySelector('[role=alert]')!.textContent).toContain("couldn't be made");
  });

  it('makes no PDF of a code that was revoked meanwhile', async () => {
    await show();
    await press('View and print');
    imageResult = { kind: 'revoked' };
    await press('Download PDF', openDialog()!);
    expect(sheets).toEqual([]);
    expect(openDialog()).toBeNull();
  });

  it('reloads the list when the code was revoked by someone else', async () => {
    await show();
    imageResult = { kind: 'revoked' };
    listed = [code('Door', { status: 'REVOKED' })];
    await press('View and print');
    expect(openDialog()).toBeNull();
    expect(text()).toContain('was revoked by someone else');
    expect(text()).toContain('Revoked codes (1)');
  });
});
