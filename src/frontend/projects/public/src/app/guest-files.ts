import { Injectable } from '@angular/core';
import { routingFile } from './address';
import { Design } from './design';
import { Schedule } from './schedule';

/**
 * The published static files a guest's browser reads (doc 06 §6.1, §6.2; D7-3): nothing else is requested, and there
 * is no client for the API. Unknown fields are ignored and optional ones may be missing (D7-14). The shared examples in
 * `tests/guest-files` are what the backend writes.
 */
export type Localized = Readonly<Record<string, string>>;

export interface Money {
  readonly amount: number;
  readonly currency: string;
}

/** `/data/qr/{code}.json` or `/data/routes/{tenant}/{location}.json`; a revoked code has only its status. */
export interface RouteFile {
  readonly status?: string;
  readonly tenantId?: string;
  readonly manifest?: string;
}

export interface MenuEntry {
  /** Null or absent: always available. */
  readonly schedule?: Schedule | null;
  readonly menuId: string;
  readonly snapshotKey: string;
  readonly name?: Localized;
}

export interface Manifest {
  readonly schemaVersion: number;
  readonly status: string;
  /** The location's time zone; the schedules are in its local time. */
  readonly timeZone?: string;
  readonly defaultLanguage?: string;
  /** The languages the restaurant offers. */
  readonly languages?: readonly string[];
  readonly menus?: readonly MenuEntry[];
  readonly businessName?: string;
  readonly locationName?: string;
  /** Absent until the owner chooses: then nothing is said about tax (D7-9). */
  readonly taxInclusive?: boolean | null;
  readonly priceNote?: Localized;
}

export interface Rendition {
  readonly width: number;
  readonly height: number;
  readonly key: string;
}

export interface Photo {
  readonly assetId: string;
  readonly renditions: readonly Rendition[];
}

export interface Variant {
  readonly id: string;
  readonly name: Localized;
  readonly price: Money;
  readonly calories: number | null;
}

export interface ModifierGroup {
  readonly id: string;
  readonly name: Localized;
  readonly options: readonly {
    readonly id: string;
    readonly name: Localized;
    readonly priceDelta: Money;
  }[];
}

export interface MenuItem {
  readonly id: string;
  readonly name: Localized;
  readonly description: Localized;
  readonly price: Money | null;
  readonly variants: readonly Variant[];
  readonly modifierGroups: readonly ModifierGroup[];
  readonly calories: number | null;
  readonly soldOut: boolean;
  /** Canonical codes (FR-CAT-04). An empty list says nothing: the owner may not have filled it in. */
  readonly allergens?: readonly string[];
  readonly dietary?: readonly string[];
  readonly image: Photo | null;
}

export interface MenuSection {
  readonly id: string;
  readonly name: Localized;
  readonly description: Localized;
  readonly items: readonly MenuItem[];
}

export interface Snapshot {
  readonly schemaVersion: number;
  readonly menuId: string;
  readonly name: Localized;
  readonly description: Localized;
  readonly sections: readonly MenuSection[];
  /** Absent: the standard MenuX look (doc 13 §1l). */
  readonly design?: Design | null;
}

/** The only format version this app reads (manifest and snapshot). */
export const SCHEMA_VERSION = 1;

/** A slow connection is given this long per file before "Try again" is offered. */
const TIMEOUT_MS = 20_000;

/** Public address of a file from its key. */
export function fileUrl(key: string): string {
  return `/${key}`;
}

@Injectable({ providedIn: 'root' })
export class GuestFiles {
  /** The routing file of the address the guest opened, or null for any other address. */
  entry(): string | null {
    return routingFile(window.location.pathname);
  }

  /** What an `<img>` needs to choose the right file for its place on the page. */
  photo(tenantId: string, photo: Photo | null) {
    if (!photo?.renditions.length) {
      return null;
    }
    const files = [...photo.renditions].sort((a, b) => a.width - b.width);
    return {
      assetId: photo.assetId,
      width: files[0].width,
      height: files[0].height,
      src: this.photoUrl(tenantId, photo, files[0]),
      srcset: files.map((f) => `${this.photoUrl(tenantId, photo, f)} ${f.width}w`).join(', '),
    };
  }

  /**
   * Public address of a photo file (D7-10): the snapshot has the key in the private bucket, and the published copy is
   * `data/t/{tenantId}/photos/{assetId}/{file name}`.
   */
  protected photoUrl(tenantId: string, photo: Photo, rendition: Rendition): string {
    const file = rendition.key.slice(rendition.key.lastIndexOf('/') + 1);
    return fileUrl(`data/t/${tenantId}/photos/${photo.assetId}/${file}`);
  }

  /**
   * The file's content, or null when it doesn't exist (404). Everything else (no connection, a server error, a page
   * that isn't JSON) throws, so a guest is never told that a menu is gone when it only couldn't be loaded.
   * `fresh` asks the server again instead of using the browser's copy.
   */
  async read<T>(key: string, fresh = false): Promise<T | null> {
    const response = await fetch(fileUrl(key), {
      cache: fresh ? 'no-cache' : 'default',
      credentials: 'omit',
      signal: AbortSignal.timeout(TIMEOUT_MS),
    });
    if (response.status === 404) {
      return null;
    }
    if (!response.ok) {
      throw new Error(`${response.status} for ${key}`);
    }
    return (await response.json()) as T;
  }
}
