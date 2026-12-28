import { Injectable } from '@angular/core';
import { GuestFiles, Manifest, Photo, Rendition, Snapshot } from './guest-files';

/** What the admin app sends into the preview frame: the backend's preview answer, plus addresses staff may open. */
export interface PreviewContent {
  readonly tenantId: string;
  readonly snapshotKey: string;
  readonly manifest: Manifest;
  readonly snapshot: Snapshot;
  /** `{assetId}/{width}` → a private, short-lived address: unpublished photos have no public one (D7-10). */
  readonly photos: Readonly<Record<string, string>>;
}

/** The guest app's files, taken from the admin app instead of the published ones. Only in the preview build. */
@Injectable()
export class PreviewFiles extends GuestFiles {
  content!: PreviewContent;

  override entry(): string {
    return 'preview-entry';
  }

  override photo(tenantId: string, photo: Photo | null) {
    const known = photo?.renditions.filter(
      (r) => this.content.photos[`${photo.assetId}/${r.width}`],
    );
    return photo && known?.length ? super.photo(tenantId, { ...photo, renditions: known }) : null;
  }

  protected override photoUrl(_tenantId: string, photo: Photo, rendition: Rendition): string {
    return this.content.photos[`${photo.assetId}/${rendition.width}`];
  }

  override async read<T>(key: string, fresh = false): Promise<T | null> {
    const { tenantId, snapshotKey, manifest, snapshot } = this.content;
    const own: Readonly<Record<string, unknown>> = {
      'preview-entry': { status: 'active', tenantId, manifest: 'preview-manifest' },
      'preview-manifest': manifest,
      [snapshotKey]: snapshot,
    };
    // Only the page's own words are real files here; nothing else may be read.
    return key in own ? (own[key] as T) : super.read<T>(`preview/${key}`, fresh);
  }
}
