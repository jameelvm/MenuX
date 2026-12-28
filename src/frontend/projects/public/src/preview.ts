import { ApplicationRef } from '@angular/core';
import { bootstrapApplication } from '@angular/platform-browser';
import { App } from './app/app';
import { appConfig } from './app/app.config';
import { Look } from './app/design';
import { GuestFiles } from './app/guest-files';
import { PreviewContent, PreviewFiles } from './app/preview-files';

/*
 * The same guest page (component, templates, styles, designs) inside the admin app's preview frame (MB-8). A build of
 * its own (configuration `preview`, served at /preview/ of the admin host), so guests never download this file.
 *
 * The frame says it is ready, and the admin app answers with the content. Only the page around this frame, on the same
 * host, is listened to. A later message brings another design for the same menu: the page changes its look in place.
 */
const files = new PreviewFiles();
let app: Promise<ApplicationRef> | null = null;

window.addEventListener('message', (event: MessageEvent) => {
  if (event.origin !== location.origin || event.source !== window.parent) {
    return;
  }
  if (event.data?.type !== 'menux-preview') {
    return;
  }
  files.content = event.data.content as PreviewContent;
  if (app) {
    void app.then((ref) => ref.injector.get(Look).use(files.content.snapshot.design));
  } else {
    app = bootstrapApplication(App, {
      providers: [...appConfig.providers, { provide: GuestFiles, useValue: files }],
    });
    app.catch((error) => console.error(error));
  }
});
window.parent.postMessage({ type: 'menux-preview-ready' }, location.origin);
