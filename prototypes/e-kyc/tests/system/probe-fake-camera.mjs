// Does the browser's fake camera survive on its own? A bare page, no E-KYC code: open the camera and read pixels as
// automatic capture does. Used to tell a browser/harness fault from an application fault.
//   node tests/system/probe-fake-camera.mjs <msedge|chrome> [trials]
import { chromium } from 'playwright-core';

const channel = process.argv[2] ?? 'msedge';
const trials = Number(process.argv[3] ?? 6);
const outcomes = [];
for (let t = 1; t <= trials; t++) {
  const browser = await chromium.launch({ channel, headless: true, args: ['--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream'] });
  const context = await browser.newContext({ viewport: { width: 1440, height: 1100 }, permissions: ['camera'] });
  await context.route('http://localhost:4999/', (r) => r.fulfill({ contentType: 'text/html', body: '<video autoplay muted playsinline></video>' }));
  const page = await context.newPage();
  await page.goto('http://localhost:4999/');
  const result = await page.evaluate(async () => {
    const video = document.querySelector('video');
    const stream = await navigator.mediaDevices.getUserMedia({ video: { width: { ideal: 1920 }, height: { ideal: 1080 } } });
    video.srcObject = stream;
    const began = Date.now();
    let ended = null;
    stream.getVideoTracks()[0].addEventListener('ended', () => (ended = Date.now() - began));
    const canvas = document.createElement('canvas');
    canvas.width = 160;
    canvas.height = 90;
    const ctx = canvas.getContext('2d', { willReadFrequently: true });
    while (Date.now() - began < 20000 && ended === null) {
      await new Promise((r) => setTimeout(r, 300));
      ctx.drawImage(video, 0, 0, 160, 90);
      ctx.getImageData(0, 0, 160, 90);
    }
    const devices = (await navigator.mediaDevices.enumerateDevices()).filter((d) => d.kind === 'videoinput').length;
    return { ended, devices };
  });
  outcomes.push(result);
  console.log(`${channel} trial ${t}: ${result.ended === null ? 'camera stayed for 20 s' : `track ended by the browser after ${result.ended} ms, ${result.devices} camera(s) left`}`);
  await browser.close();
}
console.log(`${channel}: ${outcomes.filter((o) => o.ended !== null).length}/${trials} trials lost the camera`);
