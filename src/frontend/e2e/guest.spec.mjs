import AxeBuilder from '@axe-core/playwright';
import { expect, test as base } from '@playwright/test';
import { addresses } from './site.mjs';

/** What "full support" means (doc 04 §6.2.2), in English and Arabic, plus accessibility and size. */
const test = base.extend({
  /** Every test fails on a script error or a blocked resource (Content-Security-Policy), unless it expects them. */
  problems: [
    async ({ page }, use) => {
      const problems = [];
      page.on('pageerror', (error) => problems.push(String(error)));
      page.on('console', (message) => {
        // A missing or failing example file is reported by the browser as an error of its own.
        if (
          message.type() === 'error' &&
          !/Failed to load resource|status of (404|503)/.test(message.text())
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
  },
  {
    name: 'Arabic',
    address: addresses.arabic,
    dir: 'rtl',
    title: 'قائمة اليوم',
    dish: 'حمص كلاسيكي',
  },
];
const root = (page) => page.locator('html');
const title = (page) => page.getByRole('heading', { level: 2 });
/** A message page has no restaurant header, so its title is the page's main heading. */
const notice = (page) => page.getByRole('heading', { level: 1 });

for (const { name, address, dir, title: menuName, dish } of LANGUAGES) {
  test.describe(name, () => {
    test('the QR address opens the menu with its photos and fonts', async ({ page }) => {
      await page.goto(address);
      await expect(title(page)).toHaveText(menuName);
      await expect(root(page)).toHaveAttribute('dir', dir);
      await expect(page.locator('.dish')).toHaveCount(60);

      const photo = page.locator('.dish', { hasText: dish }).locator('img');
      await photo.scrollIntoViewIfNeeded();
      await expect.poll(() => photo.evaluate((img) => img.naturalWidth)).toBeGreaterThan(0);
      const fonts = await page.evaluate(async () => {
        await document.fonts.ready;
        return [...document.fonts]
          .filter((f) => f.status === 'loaded')
          .map((f) => `${f.family} ${f.unicodeRange}`);
      });
      expect(fonts.some((f) => f.includes('Readex') && (dir === 'ltr' || f.includes('U+6')))).toBe(
        true,
      );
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

for (const { name, address, title: menuName } of LANGUAGES) {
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
      (r) => r.resourceType() !== 'image' && !r.url().endsWith('.ico'),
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
