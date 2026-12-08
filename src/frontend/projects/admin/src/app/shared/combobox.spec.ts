import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { ComboGroup, Combobox, filterGroups, searchWords } from './combobox';

const groups: ComboGroup[] = [
  {
    labelKey: 'suggested',
    options: [{ value: 'Asia/Dubai', label: 'Asia/Dubai', detail: 'UTC+04:00' }],
  },
  {
    labelKey: 'all',
    options: [
      { value: 'America/New_York', label: 'America/New_York', detail: 'UTC−05:00' },
      { value: 'Asia/Dubai', label: 'Asia/Dubai', detail: 'UTC+04:00' },
      { value: 'Europe/London', label: 'Europe/London', detail: 'UTC+00:00', keywords: 'gmt' },
    ],
  },
];

describe('combobox search', () => {
  it('splits on spaces, slashes, underscores and hyphens', () => {
    expect(searchWords(' America/New_York ')).toEqual(['america', 'new', 'york']);
  });

  it('matches every word anywhere, case-insensitive, and lists each option once', () => {
    expect(filterGroups(groups, 'new york').flatMap((g) => g.options.map((o) => o.value))).toEqual([
      'America/New_York',
    ]);
    expect(filterGroups(groups, 'DUBAI').map((g) => [g.labelKey, g.options.length])).toEqual([
      ['suggested', 1],
    ]);
    expect(filterGroups(groups, 'gmt').flatMap((g) => g.options.map((o) => o.value))).toEqual([
      'Europe/London',
    ]);
    expect(filterGroups(groups, 'zzz')).toEqual([]);
  });

  it('shows everything for an empty query, without repeating suggested options', () => {
    const result = filterGroups(groups, '');
    expect(result.map((g) => g.options.length)).toEqual([1, 2]);
  });
});

@Component({
  imports: [Combobox],
  template: `<adm-combobox
    inputId="z"
    [groups]="groups"
    [value]="value()"
    (valueChange)="value.set($event)"
  />`,
})
class Host {
  readonly groups = groups;
  readonly value = signal('America/New_York');
}

describe('Combobox', () => {
  async function setup() {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(Host);
    await fixture.whenStable();
    const input = fixture.nativeElement.querySelector('input') as HTMLInputElement;
    const key = async (k: string) => {
      input.dispatchEvent(
        new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true }),
      );
      await fixture.whenStable();
    };
    const type = async (text: string) => {
      input.value = text;
      input.dispatchEvent(new Event('input', { bubbles: true }));
      await fixture.whenStable();
    };
    return { fixture, input, key, type };
  }

  it('is a closed combobox showing the chosen value with its detail', async () => {
    const { input } = await setup();
    expect(input.getAttribute('role')).toBe('combobox');
    expect(input.getAttribute('aria-expanded')).toBe('false');
    expect(input.value).toBe('America/New_York (UTC−05:00)');
  });

  it('opens with Down on the chosen option, moves, and chooses with Enter', async () => {
    const { fixture, input, key } = await setup();
    await key('ArrowDown');
    expect(input.getAttribute('aria-expanded')).toBe('true');
    const active = () =>
      fixture.nativeElement.querySelector(`#${input.getAttribute('aria-activedescendant')}`);
    expect(active().textContent).toContain('America/New_York');
    await key('ArrowDown');
    expect(active().textContent).toContain('Europe/London');
    await key('Enter');
    expect(fixture.componentInstance.value()).toBe('Europe/London');
    expect(input.getAttribute('aria-expanded')).toBe('false');
  });

  it('filters while typing and Escape restores the chosen value', async () => {
    const { fixture, input, key, type } = await setup();
    await type('dub');
    expect(fixture.nativeElement.querySelectorAll('[role=option]').length).toBe(1);
    await key('Escape');
    expect(input.getAttribute('aria-expanded')).toBe('false');
    expect(fixture.componentInstance.value()).toBe('America/New_York');
    expect(input.value).toBe('America/New_York (UTC−05:00)');
  });

  it('keeps focus in the field when the panel or its scrollbar is pressed', async () => {
    const { fixture, key } = await setup();
    await key('ArrowDown');
    const press = new MouseEvent('mousedown', { bubbles: true, cancelable: true });
    fixture.nativeElement.querySelector('.combo-panel').dispatchEvent(press);
    expect(press.defaultPrevented).toBe(true);
  });

  it('says when nothing matches and Enter then chooses nothing', async () => {
    const { fixture, key, type } = await setup();
    await type('zzz');
    expect(fixture.nativeElement.querySelector('.combo-empty')).not.toBeNull();
    await key('Enter');
    expect(fixture.componentInstance.value()).toBe('America/New_York');
  });
});
