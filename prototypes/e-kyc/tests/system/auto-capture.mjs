// Browser-test helpers for automatic capture: there is no shutter to press, so a test shows a synthetic picture and waits
// for the application to upload it by itself. Uploads are counted from the real API responses.

const UPLOAD = /\/api\/kyc\/sessions\/[^/]+\/(capture|requirements\/[^/]+\/sides\/[^/]+\/capture)$/;

/** Count this page's accepted uploads and checks from the start. Call once per new page. */
export function watchUploads(page) {
  page.uploads = 0;
  page.taken = 0;
  page.checks = 0;
  page.shutterClicks = 0;
  page.on('response', (r) => {
    if (r.request().method() !== 'POST') return;
    const path = new URL(r.url()).pathname;
    if (path.endsWith('/capture-check')) page.checks++;
    else if (UPLOAD.test(path) && r.status() === 200) page.uploads++;
  });
  return page;
}

/**
 * Waits for the next upload the application makes by itself. `onCameraError` handles the known fake-camera drop (it throws
 * for anything else).
 */
export async function autoCaptured(page, label, { timeout = 150000, onCameraError } = {}) {
  const wanted = ++page.taken;
  const until = Date.now() + timeout;
  let cameraErrors = 0;
  while (page.uploads < wanted) {
    if (await page.locator('.veil-error').count()) {
      if (!onCameraError) throw new Error(`${label}: camera error: ${await page.locator('.veil-error').innerText()}`);
      await onCameraError(page, label, ++cameraErrors);
    }
    if (Date.now() > until) {
      const status = await page.locator('[data-testid="auto-capture"]').innerText().catch(() => '(no capture status)');
      throw new Error(`${label}: nothing was captured automatically within ${timeout} ms; screen says: ${status.replace(/\s+/g, ' ')}`);
    }
    await page.waitForTimeout(100);
  }
}

/** The status line of automatic capture contains the given text. */
export const waitStatus = (page, pattern, timeout = 60000) =>
  page.waitForFunction(
    (src) => new RegExp(src, 'i').test(document.querySelector('[data-testid="auto-status"]')?.textContent ?? ''),
    pattern.source,
    { timeout },
  );

/** Python lines that add the synthetic selfie and the passport whose date of birth disagrees with its MRZ (goes to review). */
export const EXTRA_CARD_LINES = [
  'from tests.fixtures.synthetic_faces import face_jpeg',
  '(out / "FACE.jpg").write_bytes(face_jpeg())',
  'from PIL import ImageDraw',
  'from tests.fixtures.synthetic_cards import render_card, _place, _font',
  'c = render_card("PASSPORT"); d = ImageDraw.Draw(c)',
  'd.rectangle([636, 314, 800, 350], fill=(240, 238, 230)); d.text((640, 315), "15/08/1991", fill=(20, 20, 30), font=_font(28))',
  '_place(c).save(out / "PASSPORT_REVIEW_FRONT.jpg", "JPEG", quality=90)',
  // A PAN back of its own: the application refuses the front shown a second time as the back.
  'b = render_card("OTHER"); b.paste((225, 235, 245), (0, 0, b.width, b.height)); d = ImageDraw.Draw(b)',
  'd.text((60, 120), "If this card is lost, please return it to:", fill=(20, 20, 30), font=_font(30))',
  'd.text((60, 200), "INCOME TAX PAN SERVICES UNIT", fill=(20, 20, 30), font=_font(32))',
  'd.text((60, 260), "12 DEMO STREET, TESTCITY 400001", fill=(20, 20, 30), font=_font(30))',
  '_place(b).save(out / "PAN_BACK.jpg", "JPEG", quality=90)',
];

/**
 * Edge's built-in fake camera ends its own track after a few seconds in about half of launches and then reports no camera
 * at all, with or without this application (see probe-fake-camera.mjs). For Edge only, getUserMedia is replaced by a moving
 * canvas stream, so the application can still be tested there. Chrome keeps its own fake device. Call right after newContext.
 */
export async function stableCamera(context, channel) {
  if (channel !== 'msedge') return;
  await context.addInitScript(() => {
    const open = () => {
      const canvas = document.createElement('canvas');
      canvas.width = 1280;
      canvas.height = 720;
      const ctx = canvas.getContext('2d');
      let n = 0;
      const paint = () => {
        ctx.fillStyle = '#3d6b4f';
        ctx.fillRect(0, 0, 1280, 720);
        ctx.fillStyle = '#e8e2d0';
        ctx.beginPath();
        ctx.arc(200 + ((n++ * 90) % 880), 360, 170, 0, Math.PI * 2);
        ctx.fill();
      };
      paint();
      setInterval(paint, 100); // never still: nothing is captured until a test shows a card
      return canvas.captureStream(10);
    };
    navigator.mediaDevices.getUserMedia = async () => open();
    navigator.mediaDevices.enumerateDevices = async () => [{ kind: 'videoinput', deviceId: 'synthetic', label: 'Synthetic camera', groupId: 'test' }];
  });
}

/** After a failed step: what each open page shows and whether the browser still has a camera. */
export async function describeScreens(browser) {
  for (const [i, context] of browser.contexts().entries())
    for (const page of context.pages()) {
      const info = await page.evaluate(async () => ({
        screen: (document.querySelector('app-camera-workspace') ?? document.body).innerText.replace(/\s+/g, ' ').slice(0, 300),
        cameras: (await navigator.mediaDevices.enumerateDevices()).filter((d) => d.kind === 'videoinput').length,
      })).catch((e) => ({ error: e.message }));
      console.log(`    [screen ${i}] ${JSON.stringify(info)}`);
    }
}
