import AxeBuilder from '@axe-core/playwright';
import { expect, test as base } from '@playwright/test';
import { DESIGNS, addresses, combinations, previews } from './site.mjs';

/** What "full support" means (doc 04 §6.2.2), in English and Arabic, plus accessibility and size. */
const test = base.extend({
  /** Every test fails on a script error or a blocked resource (Content-Security-Policy), unless it expects them. */
  problems: [
    async ({ page }, use) => {
      const problems = [];
      page.on('pageerror', (error) => problems.push(String(error)));
      page.on('console', (message) => {
        // A missing or failing example file is reported by the browser as an error of its own.
        // Firefox says the same about the stylesheet of an unknown design in its own words.
        if (
          message.type() === 'error' &&
          !/Failed to load resource|status of (404|503)|(design|type)-[a-z-]+-99\.css.*MIME type/.test(
            message.text(),
          )
        ) {
          problems.push(message.text());
        }
      });
      await use(problems);
      expect(problems).toEqual([]);
    },
    { auto: true },
  ],
});

const LANGUAGES = [
  {
    name: 'English',
    address: addresses.menu,
    dir: 'ltr',
    title: 'All Day Menu',
    dish: 'Classic Hummus',
    font: 'Readex',
  },
  {
    name: 'Arabic',
    address: addresses.arabic,
    dir: 'rtl',
    title: 'قائمة اليوم',
    dish: 'حمص كلاسيكي',
    font: 'Readex',
  },
  // The same page in an approved design (doc 13 §1l): everything the standard look must do, it must do too.
  {
    name: 'English, Classic Heritage',
    address: addresses.heritage,
    dir: 'ltr',
    title: 'All Day Menu',
    font: 'Heritage',
    design: 'classic-heritage',
  },
  {
    name: 'Arabic, Classic Heritage',
    address: addresses.heritageArabic,
    dir: 'rtl',
    title: 'قائمة اليوم',
    font: 'Heritage Arabic',
    design: 'classic-heritage',
  },
  {
    name: 'English, Garden Fresh',
    address: addresses.garden,
    dir: 'ltr',
    title: 'All Day Menu',
    font: 'Garden',
    design: 'garden-fresh',
    unused: ['Heritage', 'Noto Serif'],
    photos: 8,
  },
  {
    name: 'Arabic, Garden Fresh',
    address: addresses.gardenArabic,
    dir: 'rtl',
    title: 'قائمة اليوم',
    font: 'Readex',
    design: 'garden-fresh',
    unused: ['Heritage', 'Noto Serif', 'Garden'],
    photos: 8,
  },
  {
    name: 'English, Modern Minimal',
    address: addresses.minimal,
    dir: 'ltr',
    title: 'All Day Menu',
    font: 'Readex',
    design: 'modern-minimal',
    unused: ['Heritage', 'Noto Serif', 'Garden'],
  },
  {
    name: 'Arabic, Modern Minimal',
    address: addresses.minimalArabic,
    dir: 'rtl',
    title: 'قائمة اليوم',
    font: 'Readex',
    design: 'modern-minimal',
    unused: ['Heritage', 'Noto Serif', 'Garden'],
  },
  {
    name: 'English, Rustic Vintage',
    address: addresses.rustic,
    dir: 'ltr',
    title: 'All Day Menu',
    font: 'Rustic',
    design: 'rustic-vintage',
    unused: ['Readex', 'Noto Serif', 'Garden'],
  },
  {
    name: 'Arabic, Rustic Vintage',
    address: addresses.rusticArabic,
    dir: 'rtl',
    title: 'قائمة اليوم',
    font: 'Rustic Arabic',
    design: 'rustic-vintage',
    unused: ['Readex', 'Noto Serif', 'Garden'],
  },
  {
    name: 'English, Contemporary Arabic',
    address: addresses.arch,
    dir: 'ltr',
    title: 'All Day Menu',
    font: 'Arabesque',
    design: 'contemporary-arabic',
    unused: ['Heritage', 'Noto Serif', 'Garden', 'Rustic'],
  },
  {
    name: 'Arabic, Contemporary Arabic',
    address: addresses.archArabic,
    dir: 'rtl',
    title: 'قائمة اليوم',
    font: 'Readex',
    design: 'contemporary-arabic',
    unused: ['Heritage', 'Noto Serif', 'Garden', 'Rustic', 'Arabesque'],
  },
  {
    name: 'English, Dark Elegance',
    address: addresses.dark,
    dir: 'ltr',
    title: 'All Day Menu',
    font: 'Elegance',
    design: 'dark-elegance',
    unused: ['Readex', 'Noto Serif', 'Garden'],
  },
  {
    name: 'Arabic, Dark Elegance',
    address: addresses.darkArabic,
    dir: 'rtl',
    title: 'قائمة اليوم',
    font: 'Elegance Arabic',
    design: 'dark-elegance',
    unused: ['Readex', 'Noto Serif', 'Garden'],
  },
  {
    name: 'English, Modern Bistro',
    address: addresses.bistro,
    dir: 'ltr',
    title: 'All Day Menu',
    font: 'Bistro',
    design: 'modern-bistro',
    unused: ['Heritage', 'Noto Serif', 'Garden', 'Rustic', 'Elegance'],
    photos: 69,
  },
  {
    name: 'Arabic, Modern Bistro',
    address: addresses.bistroArabic,
    dir: 'rtl',
    title: 'قائمة اليوم',
    font: 'Readex',
    design: 'modern-bistro',
    unused: ['Heritage', 'Noto Serif', 'Garden', 'Rustic', 'Elegance', 'Bistro'],
    photos: 69,
  },
  {
    name: 'English, Rustic Bistro',
    address: addresses.turns,
    dir: 'ltr',
    title: 'All Day Menu',
    font: 'Trattoria',
    design: 'rustic-bistro',
    unused: ['Readex', 'Noto Serif', 'Garden', 'Bistro'],
    photos: 35,
  },
  {
    name: 'Arabic, Rustic Bistro',
    address: addresses.turnsArabic,
    dir: 'rtl',
    title: 'قائمة اليوم',
    font: 'Readex',
    design: 'rustic-bistro',
    unused: ['Heritage', 'Noto Serif', 'Garden', 'Trattoria', 'Bistro'],
    photos: 35,
  },
];
const root = (page) => page.locator('html');
const title = (page) => page.getByRole('heading', { level: 2 });
/** A message page has no restaurant header, so its title is the page's main heading. */
const notice = (page) => page.getByRole('heading', { level: 1 });

for (const language of LANGUAGES) {
  const { name, address, dir, title: menuName, dish, font, design, photos } = language;
  const { unused = [design ? 'Readex' : 'Heritage'] } = language;
  test.describe(name, () => {
    test('the QR address opens the menu in its look, with its fonts', async ({ page }) => {
      await page.goto(address);
      await expect(title(page)).toHaveText(menuName);
      await expect(root(page)).toHaveAttribute('dir', dir);
      await expect(page.locator('.dish')).toHaveCount(60);

      if (design) {
        await expect(root(page)).toHaveAttribute('data-design', design);
        // A classic design shows no food photos, Garden Fresh one large photo per section, Modern Bistro one at every
        // dish, on every section button and at the top, Rustic Bistro one at the top and then in turns one large photo
        // for a section and one at each dish.
        await expect(page.locator('main img, header img')).toHaveCount(photos ?? 0);
        if (photos) {
          const photo = page.locator('.section img').first();
          await photo.scrollIntoViewIfNeeded();
          await expect.poll(() => photo.evaluate((img) => img.naturalWidth)).toBeGreaterThan(0);
        }
      } else {
        await expect(root(page)).not.toHaveAttribute('data-design');
        const photo = page.locator('.dish', { hasText: dish }).locator('img');
        await photo.scrollIntoViewIfNeeded();
        await expect.poll(() => photo.evaluate((img) => img.naturalWidth)).toBeGreaterThan(0);
      }
      const fonts = await page.evaluate(async () => {
        await document.fonts.ready;
        return [...document.fonts]
          .filter((f) => f.status === 'loaded')
          .map((f) => `${f.family} ${f.unicodeRange}`);
      });
      const loaded = (family, letters = '') =>
        fonts.some((f) => f.includes(family) && f.includes(letters));
      expect(loaded(font, dir === 'rtl' ? 'U+6' : '')).toBe(true);
      expect(unused.filter((family) => loaded(family))).toEqual([]); // only the look in use is downloaded
    });

    for (const width of [320, 390, 820, 1440, 2560]) {
      test(`nothing is cut off at ${width} px`, async ({ page }) => {
        await page.setViewportSize({ width, height: 800 });
        await page.goto(address);
        await expect(title(page)).toHaveText(menuName);
        const overflow = await page.evaluate(() => {
          const page = document.documentElement;
          const rows = '.tiles, .chips, .bar';
          const outside = [...document.querySelectorAll('main *, header *')].filter((element) => {
            const box = element.getBoundingClientRect();
            const hidden =
              element.closest(`${rows}, .visually-hidden`) || element.matches('.cover');
            return !hidden && box.width && (box.left < -1 || box.right > page.clientWidth + 1);
          });
          return {
            page: page.scrollWidth - page.clientWidth,
            outside: outside.map((e) => e.className || e.tagName),
          };
        });
        expect(overflow).toEqual({ page: 0, outside: [] });
      });
    }

    for (const colorScheme of ['light', 'dark']) {
      test(`has no accessibility problem axe can find, ${colorScheme}`, async ({ page }) => {
        test.slow();
        await page.emulateMedia({ colorScheme, reducedMotion: 'reduce' });
        const check = async () => {
          const { violations } = await new AxeBuilder({ page })
            .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
            .analyze();
          return violations.flatMap((v) =>
            v.nodes.map((n) => `${v.id}: ${n.target} ${n.failureSummary}`),
          );
        };
        await page.goto(address);
        await expect(title(page)).toHaveText(menuName);
        expect(await check()).toEqual([]);
        // Scrolled down, with the options open: on a phone the bar with the section buttons is there now.
        await page.locator('summary').first().click();
        await page.locator('.section').nth(2).scrollIntoViewIfNeeded();
        await page.waitForTimeout(300);
        expect(await check()).toEqual([]);
      });
    }
  });
}

for (const [name, heading] of [
  ['revoked', 'This QR code is no longer valid'],
  ['unavailable', "This menu isn't available right now"],
]) {
  test(`explains a ${name} address`, async ({ page }) => {
    await page.goto(addresses[name]);
    await expect(notice(page)).toHaveText(heading);
    const { violations } = await new AxeBuilder({ page }).analyze();
    expect(violations.map((v) => v.id)).toEqual([]);
  });
}

test('explains an unknown address', async ({ page }) => {
  await page.goto('/q/AAAAAAAAAAAAAAAAAAAAAA');
  await expect(notice(page)).toHaveText("We can't find this menu");
});

test('a menu that could not be loaded can be tried again', async ({ page }) => {
  let failing = true;
  await page.route('**/data/qr/*.json', (route) =>
    failing ? route.fulfill({ status: 503 }) : route.continue(),
  );
  await page.goto(addresses.menu);
  await expect(notice(page)).toHaveText("The menu couldn't be loaded");
  failing = false;
  await page.getByRole('button', { name: 'Try again' }).click();
  await expect(title(page)).toHaveText('All Day Menu');
});

test("the language list doesn't get the browser's own light box behind its white text", async ({
  page,
}) => {
  // Safari draws it unless the page says otherwise; axe reads only the page's colours and can't see it.
  await page.goto(addresses.menu);
  await expect(page.getByLabel('Language')).toHaveCSS('appearance', 'none');
});

test('changes the language and remembers it', async ({ page }) => {
  await page.goto(addresses.menu);
  await page.getByLabel('Language').selectOption('ar');
  await expect(root(page)).toHaveAttribute('dir', 'rtl');
  await expect(title(page)).toHaveText('قائمة اليوم');
  await page.reload();
  await expect(title(page)).toHaveText('قائمة اليوم');
});

test('works when the app blocks storage', async ({ page }) => {
  await page.addInitScript(() => {
    Object.defineProperty(window, 'localStorage', {
      get() {
        throw new DOMException('Blocked', 'SecurityError');
      },
    });
  });
  await page.goto(addresses.menu);
  await expect(title(page)).toHaveText('All Day Menu');
  await page.getByLabel('Language').selectOption('ar');
  await expect(root(page)).toHaveAttribute('dir', 'rtl');
});

test.describe('a design never keeps the menu from a guest', () => {
  const standardLook = async (page) => {
    await expect(title(page)).toHaveText('All Day Menu');
    await expect(root(page)).not.toHaveAttribute('data-design');
    await expect(page.locator('.dish img').first()).toBeAttached();
  };

  test('its stylesheet is missing or fails', async ({ page }) => {
    await page.route('**/design-*.css', (route) => route.fulfill({ status: 503 }));
    await page.goto(addresses.heritage);
    await standardLook(page);
  });

  test('its stylesheet never answers', async ({ page }) => {
    await page.route('**/design-*.css', () => {});
    await page.goto(addresses.heritage);
    await standardLook(page);
  });

  test("this version of the app doesn't know it yet", async ({ page }) => {
    await page.goto(addresses.heritageUnknown);
    await standardLook(page);
  });
});

/** Families and letters of the font files the page really downloaded. */
const loadedFonts = (page) =>
  page.evaluate(async () => {
    await document.fonts.ready;
    return [...document.fonts]
      .filter((f) => f.status === 'loaded')
      .map((f) => f.family.replace(/['"]/g, ''));
  });

for (const { name: key, template } of combinations) {
  for (const ar of [false, true]) {
    test.describe(`the fonts ${key} in ${ar ? 'Arabic' : 'English'}`, () => {
      test('replace the design’s own fonts, and only they are downloaded', async ({ page }) => {
        await page.goto(addresses[ar ? `${key}-ar` : key]);
        await expect(page.locator('.dish')).toHaveCount(60);
        await expect(root(page)).toHaveAttribute('data-design', template);
        await expect(root(page)).toHaveAttribute('data-typography', `${key}-1`);
        const family = `${key}-1 ${ar ? 'ar' : 'en'}`;
        await expect
          .poll(async () => [...new Set(await loadedFonts(page))].sort())
          .toEqual([`${family} heading`, `${family} text`]);
      });

      test('nothing is cut off', async ({ page }) => {
        await page.goto(addresses[ar ? `${key}-ar` : key]);
        await expect(page.locator('.dish')).toHaveCount(60);
        for (const width of [320, 390, 820, 1440]) {
          await page.setViewportSize({ width, height: 900 });
          const cut = await page.evaluate(() => {
            const wide = document.documentElement.clientWidth;
            return [...document.querySelectorAll('h1, h2, h3, h4, .price, .dish p')]
              .filter((e) => e.getClientRects().length > 0 && !e.closest('nav'))
              .filter((e) => {
                const box = e.getBoundingClientRect();
                return box.left < -1 || box.right > wide + 1 || e.scrollWidth > e.clientWidth + 2;
              })
              .filter((e) => getComputedStyle(e).display !== 'inline')
              .map((e) => `${e.tagName} ${e.textContent.trim().slice(0, 40)}`);
          });
          expect(cut, `${width} px`).toEqual([]);
          expect(
            await page.evaluate(
              () => document.documentElement.scrollWidth - document.documentElement.clientWidth,
            ),
            `${width} px`,
          ).toBeLessThanOrEqual(0);
        }
      });
    });
  }
}

test.describe('fonts never keep the menu from a guest', () => {
  test('the design’s own fonts need no further file', async ({ page }) => {
    const sheets = [];
    page.on('request', (r) => r.url().includes('/type-') && sheets.push(r.url()));
    await page.goto(addresses.ownFonts);
    await expect(page.locator('.dish')).toHaveCount(60);
    await expect(root(page)).not.toHaveAttribute('data-typography');
    expect(sheets).toEqual([]);
  });

  test('unknown fonts leave the design as it is', async ({ page }) => {
    await page.goto(addresses.unknownFonts);
    await expect(page.locator('.dish')).toHaveCount(60);
    await expect(root(page)).toHaveAttribute('data-design', 'modern-bistro');
    await expect(root(page)).not.toHaveAttribute('data-typography');
    await expect.poll(() => loadedFonts(page)).toContain('Bistro');
  });
});

test.describe("the admin app's preview", () => {
  /** Opens the preview on its own and sends it a menu, as the page around the frame does. */
  const open = async (page, name) => {
    await page.goto('/preview/index.html');
    await send(page, name);
    await expect(title(page)).toBeVisible();
  };
  const send = (page, name) =>
    page.evaluate(
      (content) => window.postMessage({ type: 'menux-preview', content }, location.origin),
      previews[name],
    );
  /** Everything a person sees: the elements in order with their place, colours and letters. */
  const drawn = (page) =>
    page.evaluate(async () => {
      await document.fonts.ready;
      return [...document.querySelectorAll('html, body, pub-root, pub-root *')].map((element) => {
        const { x, y, width, height } = element.getBoundingClientRect();
        const style = getComputedStyle(element);
        return [
          element.tagName,
          element.className?.baseVal ?? element.className,
          element.children.length ? '' : element.textContent,
          [x, y, width, height].map(Math.round).join(' '),
          style.color,
          style.backgroundColor,
          style.font,
        ].join('|');
      });
    });

  for (const name of Object.keys(previews)) {
    test(`is drawn exactly like the published page, ${name}`, async ({ page }) => {
      await page.goto(addresses[name]);
      await expect(title(page)).toBeVisible();
      const published = await drawn(page);
      await open(page, name);
      await expect.poll(async () => (await drawn(page)).join('\n')).toBe(published.join('\n'));
    });
  }

  test('changes the look in place, back to the standard look too', async ({ page }) => {
    await open(page, 'heritage');
    await expect(root(page)).toHaveAttribute('data-design', 'classic-heritage');
    await expect(page.locator('.dish img')).toHaveCount(0);
    await send(page, 'menu');
    await expect(root(page)).not.toHaveAttribute('data-design');
    await expect(page.locator('.dish img').first()).toBeAttached();
    await send(page, 'heritageDotted');
    await expect(root(page)).toHaveAttribute('data-design-price', 'dotted');
  });

  test('works in a frame, and only its own message starts it', async ({ page }) => {
    await page.route('**/host.html', (route) =>
      route.fulfill({ contentType: 'text/html', body: '<!doctype html><title>host</title>' }),
    );
    await page.goto('/host.html');
    await page.evaluate(
      (content) =>
        new Promise((resolve) => {
          const frame = document.createElement('iframe');
          frame.src = '/preview/index.html';
          frame.width = 390;
          frame.height = 700;
          addEventListener('message', ({ data, source }) => {
            if (source === frame.contentWindow && data.type === 'menux-preview-ready') {
              frame.contentWindow.postMessage({ type: 'something-else' }, location.origin);
              frame.contentWindow.postMessage({ type: 'menux-preview', content }, location.origin);
              resolve();
            }
          });
          document.body.append(frame);
        }),
      previews.heritage,
    );
    const inside = page.frameLocator('iframe');
    await expect(inside.getByRole('heading', { level: 2 })).toHaveText('All Day Menu');
    // The current section follows the frame's own scrolling, wherever the frame stands in the page around it.
    await page.evaluate(() => {
      document.querySelector('iframe').style.marginBlockStart = '320px';
    });
    await inside
      .locator('.section-title')
      .nth(3)
      .evaluate((e) => e.scrollIntoView({ behavior: 'instant' }));
    await expect(inside.locator('.chip[aria-current]')).toHaveText('Main Dishes');
  });
});

test('the options of a design change the page', async ({ page }) => {
  await page.goto(addresses.heritageDotted);
  await expect(root(page)).toHaveAttribute('data-design-price', 'dotted');
  const drawn = (selector, part) =>
    page
      .locator(selector)
      .first()
      .evaluate((e, p) => getComputedStyle(e, p).content, part);
  expect(await drawn('.dish:has(.dish-text > .price) h4', '::after')).not.toBe('none');
  expect(await drawn('pub-root', '::before')).toBe('none');
});

test.describe('Garden Fresh with the photos a restaurant has', () => {
  const large = (page, section) => page.locator('.section').nth(section).locator('.section-photo');

  test('one large photo per section, named after its dish', async ({ page }) => {
    await page.goto(addresses.garden);
    await expect(large(page, 0)).toHaveText('Classic Hummus');
    await expect(page.locator('.dish img')).toHaveCount(0);
  });

  test('the first dish that has a photo; a section without photos is only text', async ({
    page,
  }) => {
    await page.goto(addresses.gardenSome);
    const third = await page.locator('.section').first().locator('h4').nth(2).textContent();
    await expect(large(page, 0)).toHaveText(third.trim());
    await expect(large(page, 1)).toHaveCount(0);
    await expect(page.locator('.section').nth(1).locator('.dish').first()).toBeVisible();
  });

  test('no photos at all', async ({ page }) => {
    await page.goto(addresses.gardenNone);
    await expect(page.locator('.dish')).toHaveCount(60);
    await expect(page.locator('main img, header img')).toHaveCount(0);
  });

  test('a photo that fails to load is replaced by the next one', async ({ page }) => {
    await page.goto(addresses.garden);
    await expect(large(page, 0)).toHaveText('Classic Hummus');
    await large(page, 0)
      .locator('img')
      .evaluate((img) => img.dispatchEvent(new Event('error')));
    await expect(large(page, 0)).not.toHaveText('Classic Hummus');
  });

  test('or a small photo at each dish', async ({ page }) => {
    await page.goto(addresses.gardenDishes);
    await expect(page.locator('.dish img')).toHaveCount(60);
    await expect(page.locator('.section-photo')).toHaveCount(0);
  });

  for (const name of ['gardenDishes', 'gardenSome', 'gardenNone']) {
    for (const width of [320, 820, 1440]) {
      test(`${name} fits and is readable at ${width} px`, async ({ page }) => {
        test.slow();
        await page.setViewportSize({ width, height: 800 });
        await page.goto(addresses[name]);
        await expect(title(page)).toBeVisible();
        const wider = () => {
          const { scrollWidth, clientWidth } = document.documentElement;
          return scrollWidth - clientWidth;
        };
        expect(await page.evaluate(wider)).toBe(0);
        const { violations } = await new AxeBuilder({ page })
          .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
          .analyze();
        expect(violations.map((v) => v.id)).toEqual([]);
      });
    }
  }
});

test.describe('Modern Bistro with the photos a restaurant has', () => {
  const src = (photo) => photo.getAttribute('src');
  const cover = (page) => page.locator('header img.cover');

  test('the top shows another photo than the first large card', async ({ page }) => {
    await page.goto(addresses.bistro);
    const dishes = page.locator('.dish img');
    await expect(dishes).toHaveCount(60);
    expect(await src(cover(page))).toBe(await src(dishes.nth(1)));
  });

  for (const width of [768, 820, 1024]) {
    test(`on a tablet the large photos are wide, not tall, at ${width} px`, async ({ page }) => {
      await page.setViewportSize({ width, height: 1000 });
      await page.goto(addresses.bistro);
      const large = page.locator('.dish:first-child .photo');
      await expect(large).toHaveCount(8);
      const shapes = await large.evaluateAll((all) =>
        all.map((i) => i.clientWidth / i.clientHeight),
      );
      expect(Math.min(...shapes)).toBeGreaterThan(1.5);
    });
  }

  test('with small photos it is the first one, as in the standard look', async ({ page }) => {
    await page.goto(addresses.bistroSmall);
    const dishes = page.locator('.dish img');
    await expect(dishes).toHaveCount(60);
    expect(await src(cover(page))).toBe(await src(dishes.first()));
  });

  test('a dish without a photo is a plain card', async ({ page }) => {
    await page.goto(addresses.bistroSome);
    const dish = page.locator('.section').first().locator('.dish');
    await expect(dish.nth(0).locator('img')).toHaveCount(1);
    await expect(dish.nth(1).locator('img')).toHaveCount(0);
    await expect(dish.nth(1).locator('h4')).toBeVisible();
    await expect(page.locator('.section').nth(1).locator('img')).toHaveCount(0);
  });

  test('no photos at all', async ({ page }) => {
    await page.goto(addresses.bistroNone);
    await expect(page.locator('.dish')).toHaveCount(60);
    await expect(page.locator('main img, header img')).toHaveCount(0);
  });

  for (const name of ['bistroSmall', 'bistroSome', 'bistroNone']) {
    for (const width of [320, 820, 1440]) {
      test(`${name} fits and is readable at ${width} px`, async ({ page }) => {
        test.slow();
        await page.setViewportSize({ width, height: 800 });
        await page.goto(addresses[name]);
        await expect(title(page)).toBeVisible();
        const wider = () => {
          const { scrollWidth, clientWidth } = document.documentElement;
          return scrollWidth - clientWidth;
        };
        expect(await page.evaluate(wider)).toBe(0);
        const { violations } = await new AxeBuilder({ page })
          .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
          .analyze();
        expect(violations.map((v) => v.id)).toEqual([]);
      });
    }
  }
});

test.describe('Rustic Bistro with the photos a restaurant has', () => {
  const src = (photo) => photo.getAttribute('src');
  const cover = (page) => page.locator('header img.cover');
  const large = (page, section) => page.locator('.section').nth(section).locator('.section-photo');
  const small = (page, section) => page.locator('.section').nth(section).locator('.dish img');

  test('sections take turns: one large photo, then one at each dish', async ({ page }) => {
    await page.goto(addresses.turns);
    await expect(large(page, 0)).toHaveText('Classic Hummus');
    await expect(small(page, 0)).toHaveCount(0);
    await expect(large(page, 1)).toHaveCount(0);
    const dishes = await page.locator('.section').nth(1).locator('.dish').count();
    await expect(small(page, 1)).toHaveCount(dishes);
    expect(await src(cover(page))).not.toBe(await src(large(page, 0).locator('img')));
  });

  test('the first dish that has a photo; a section without photos is only text', async ({
    page,
  }) => {
    await page.goto(addresses.turnsSome);
    const third = await page.locator('.section').first().locator('h4').nth(2).textContent();
    await expect(large(page, 0)).toHaveText(third.trim());
    await expect(page.locator('.section').nth(1).locator('img')).toHaveCount(0);
    await expect(page.locator('.section').nth(1).locator('.dish').first()).toBeVisible();
  });

  test('or a small photo at each dish', async ({ page }) => {
    await page.goto(addresses.turnsBeside);
    await expect(page.locator('.dish img')).toHaveCount(60);
    await expect(page.locator('.section-photo')).toHaveCount(0);
    await expect(cover(page)).toHaveCount(1);
  });

  test('no photos at all', async ({ page }) => {
    await page.goto(addresses.turnsNone);
    await expect(page.locator('.dish')).toHaveCount(60);
    await expect(page.locator('main img, header img')).toHaveCount(0);
  });

  for (const name of ['turnsBeside', 'turnsSome', 'turnsNone']) {
    for (const width of [320, 820, 1440]) {
      test(`${name} fits and is readable at ${width} px`, async ({ page }) => {
        test.slow();
        await page.setViewportSize({ width, height: 800 });
        await page.goto(addresses[name]);
        await expect(title(page)).toBeVisible();
        const wider = () => {
          const { scrollWidth, clientWidth } = document.documentElement;
          return scrollWidth - clientWidth;
        };
        expect(await page.evaluate(wider)).toBe(0);
        const { violations } = await new AxeBuilder({ page })
          .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
          .analyze();
        expect(violations.map((v) => v.id)).toEqual([]);
      });
    }
  }
});

/** Very long names, some without a space, and every label; two plain dishes; about 200 dishes. */
for (const template of Object.keys(DESIGNS)) {
  for (const menu of ['hard', 'tiny', 'large']) {
    test(`a ${menu} menu fits, ${template}`, async ({ page }) => {
      test.slow();
      for (const language of ['', '-ar']) {
        await page.goto(addresses[`${menu}-${template}${language}`]);
        await expect(page.locator('.dish').first()).toBeVisible();
        for (const width of [320, 390, 820, 1280]) {
          await page.setViewportSize({ width, height: 800 });
          const outside = await page.evaluate(() => {
            const width = document.documentElement.clientWidth;
            const texts = 'h1, h2, h3, h4, p, li, summary, figcaption, .tile bdi';
            return [...document.querySelectorAll(texts)]
              .filter((element) => {
                const box = element.getBoundingClientRect();
                // Photos stand in a row of their own that a guest swipes; without them the names wrap.
                const swiped = element.closest('.bar, .visually-hidden, .tiles:has(img)');
                return !swiped && box.width && (box.left < -1 || box.right > width + 1);
              })
              .map((element) => element.textContent.trim().slice(0, 40));
          });
          const wider = await page.evaluate(
            () => document.documentElement.scrollWidth - document.documentElement.clientWidth,
          );
          expect({ language, width, wider, outside }).toEqual({
            language,
            width,
            wider: 0,
            outside: [],
          });
        }
      }
    });
  }
}

test('finds a dish', async ({ page }) => {
  await page.goto(addresses.menu);
  await page.getByRole('searchbox').fill('hummus');
  await expect(page.locator('.dish h4').first()).toHaveText('Classic Hummus');
  await expect(page.locator('.dish')).not.toHaveCount(60);
});

test.describe('on a phone in another time zone', () => {
  test.use({ timezoneId: 'Asia/Tokyo' });

  test("opening hours follow the restaurant's clock", async ({ page }) => {
    // Monday noon in New York, Tuesday 2:00 in Tokyo.
    await page.clock.setFixedTime(new Date('2026-12-28T17:00Z'));
    await page.goto(addresses.lunch);
    await expect(page.getByRole('main').getByRole('status')).toHaveText('Open now, until 3:00 PM');
    await page.clock.setFixedTime(new Date('2026-12-28T21:00Z'));
    await page.goto(addresses.several);
    await expect(page.locator('.menu-link')).toHaveText([
      /^Drinks/,
      /^Lunch.*Closed now.*Opens January 4 at 11:00 AM/s,
    ]);
  });
});

test('the keyboard reaches a section and the options of a dish', async ({ page, browserName }) => {
  test.skip(
    browserName === 'webkit',
    'Safari moves through buttons with Tab only when the person switches that on',
  );
  await page.goto(addresses.menu);
  await expect(title(page)).toHaveText('All Day Menu');
  const tile = page.locator('.tile', { hasText: 'Desserts' });
  for (let i = 0; i < 40 && !(await tile.evaluate((e) => e === document.activeElement)); i++) {
    await page.keyboard.press('Tab');
  }
  await expect(tile).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(page.getByRole('heading', { level: 3, name: 'Desserts' })).toBeFocused();

  const options = page.locator('summary').first();
  await options.focus();
  await page.keyboard.press('Enter');
  await expect(page.locator('details').first()).toHaveAttribute('open', '');
});

test.describe('without the app', () => {
  test('a browser with JavaScript off shows a message', async ({ browser, baseURL }) => {
    const context = await browser.newContext({ javaScriptEnabled: false, baseURL });
    const page = await context.newPage();
    await page.goto(addresses.menu);
    // Text searches skip <noscript>, so the element is looked up directly.
    await expect(page.locator('.no-script')).toBeVisible();
    await expect(page.locator('.no-script')).toContainText('This menu needs JavaScript.');
    await context.close();
  });

  test('a browser too old for the app gets a message instead of an empty page', async ({
    page,
  }) => {
    // An old browser can't read the script, which looks the same as a script that never runs.
    await page.route('**/main-*.js', (route) =>
      route.fulfill({ contentType: 'text/javascript', body: '' }),
    );
    await page.goto(addresses.menu);
    const message = page.getByText('ask the staff for a menu').first();
    await expect(message).toBeHidden();
    await expect(message).toBeVisible({ timeout: 12_000 });
  });
});

const VISITS = [
  ...LANGUAGES,
  ...combinations.flatMap(({ name: key }) => [
    { name: `English, ${key}`, address: addresses[key], title: 'All Day Menu' },
    { name: `Arabic, ${key}`, address: addresses[`${key}-ar`], title: 'قائمة اليوم' },
  ]),
];
for (const { name, address, title: menuName } of VISITS) {
  test(`the first visit stays under 150 KB in ${name} (NFR-PERF-02)`, async ({ page }, info) => {
    test.skip(info.project.name !== 'chrome-phone', 'Measured once');
    const requests = [];
    page.on('requestfinished', (request) => requests.push(request));
    await page.goto(address);
    await expect(title(page)).toHaveText(menuName);
    await page.waitForLoadState('networkidle');
    let total = 0;
    const lines = [];
    for (const request of requests.filter(
      (r) =>
        (r.resourceType() !== 'image' || r.url().endsWith('.svg')) && !r.url().endsWith('.ico'),
    )) {
      const { responseBodySize, responseHeadersSize } = await request.sizes();
      total += responseBodySize + responseHeadersSize;
      lines.push(
        `${responseBodySize + responseHeadersSize} ${new URL(request.url()).pathname.slice(0, 60)}`,
      );
    }
    console.log(`First visit in ${name}: ${(total / 1000).toFixed(1)} KB\n  ${lines.join('\n  ')}`);
    expect(requests.length).toBeGreaterThan(8);
    expect(total).toBeLessThan(150_000);
  });
}
