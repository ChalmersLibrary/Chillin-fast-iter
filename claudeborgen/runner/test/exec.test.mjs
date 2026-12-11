// exec.mjs: the timeout must stop the whole command, not only the bash that runs it. Build and test
// commands are "a && b && c", so bash forks the real work (dotnet test, ...) as children; killing
// bash alone left them running, and the runner waited for them anyway (2026-12-10 review).
import { test } from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { runShell } from "../lib/exec.mjs";

function alive(pid) {
  try { process.kill(pid, 0); return true; } catch { return false; }
}

test("a timeout stops a compound command and returns promptly", async () => {
  const started = Date.now();
  const result = await runShell("sleep 20 && echo klar", { timeoutMs: 500 });
  const elapsed = Date.now() - started;

  assert.equal(result.timedOut, true);
  assert.equal(result.code, null);
  assert.ok(elapsed < 5000, `took ${elapsed} ms - the runner waited for the command anyway`);
  assert.doesNotMatch(result.output, /klar/);
});

test("a timeout also stops what the command started", async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "exec-test-"));
  const pidFile = path.join(dir, "pid");
  // The child writes its pid and then waits, like a hanging test host under dotnet test.
  const started = Date.now();
  await runShell(`sleep 30 & echo $! > ${pidFile}; wait`, { timeoutMs: 500 });
  assert.ok(Date.now() - started < 5000, "the runner waited for the command anyway");

  const pid = Number(fs.readFileSync(pidFile, "utf8"));
  await new Promise((r) => setTimeout(r, 200));
  assert.equal(alive(pid), false, `pid ${pid} kept running after the timeout`);
});

test("a command that finishes in time is unaffected", async () => {
  const result = await runShell("echo hej && exit 3", { timeoutMs: 5000 });

  assert.equal(result.timedOut, false);
  assert.equal(result.code, 3);
  assert.match(result.stdout, /hej/);
});
