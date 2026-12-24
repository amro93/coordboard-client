// Probe, never merged: what does Chromium say about being online where only the loopback interface exists?
import http from "node:http";
import { readFileSync } from "node:fs";
import { chromium } from "@playwright/test";
const server = http.createServer((_, res) => res.end("<title>probe</title>")).listen(0, "localhost");
await new Promise((r) => server.once("listening", r));
const browser = await chromium.launch();
const page = await browser.newPage();
await page.goto(`http://localhost:${server.address().port}/`);
const interfaces = readFileSync("/proc/net/dev", "utf8").split("\n").slice(2).map((l) => l.split(":")[0].trim()).filter(Boolean);
console.log(`PROBE interfaces=${interfaces.join(",")} title=${await page.title()} onLine=${await page.evaluate(() => navigator.onLine)}`);
await page.waitForTimeout(3000);
console.log(`PROBE after 3 s onLine=${await page.evaluate(() => navigator.onLine)}`);
await browser.close();
server.close();
