// Running commands (build, tests, git, claude) with a timeout, keeping the tail of the output for
// summaries shown to the object owner / IT.
import { spawn } from "node:child_process";

export const TAIL_CHARS = 4000;

export function tail(text, chars = TAIL_CHARS) {
  return text.length <= chars ? text : "…" + text.slice(-chars);
}

// Every command runs in its own process group, so a timeout can stop all of it: build and test
// commands are "a && b && c", and killing only the bash that runs them left dotnet test & co.
// running - and holding the output pipes, so the runner waited for them anyway. The groups are
// also stopped when the runner exits, since being in their own group they no longer get the
// terminal's Ctrl-C.
const running = new Set();

function killGroup(pid, signal) {
  try { process.kill(-pid, signal); } catch { /* already gone */ }
}

process.on("exit", () => { for (const pid of running) killGroup(pid, "SIGKILL"); });

// After a timeout: SIGTERM first (claude saves its session), SIGKILL after 10 s, and after 15 s
// stop waiting for the output even if something outside the group still holds the pipes.
const KILL_GRACE_MS = 15000;

// Resolves { code, stdout, stderr, output, timedOut } - never rejects on a non-zero exit, only on
// failing to start at all.
export function run(command, args, { cwd, timeoutMs, input } = {}) {
  return new Promise((resolve, reject) => {
    const child = spawn(command, args, { cwd, stdio: ["pipe", "pipe", "pipe"], detached: true });
    let stdout = "";
    let stderr = "";
    let output = "";
    let timedOut = false;
    let settled = false;

    if (child.pid) running.add(child.pid);

    const finish = (code) => {
      if (settled) return;
      settled = true;
      if (timer) clearTimeout(timer);
      running.delete(child.pid);
      resolve({ code: timedOut ? null : code, stdout, stderr, output, timedOut });
    };

    child.stdout.on("data", (d) => { stdout += d; output += d; });
    child.stderr.on("data", (d) => { stderr += d; output += d; });
    child.on("error", (e) => { running.delete(child.pid); reject(e); });

    const timer = timeoutMs
      ? setTimeout(() => {
          timedOut = true;
          killGroup(child.pid, "SIGTERM");
          setTimeout(() => killGroup(child.pid, "SIGKILL"), 10000).unref();
          // Something that left the group (setsid) may still hold the pipes: don't wait on it.
          setTimeout(() => {
            child.stdout.destroy();
            child.stderr.destroy();
            finish(null);
          }, KILL_GRACE_MS).unref();
        }, timeoutMs)
      : null;

    child.on("close", (code) => finish(code));

    if (input !== undefined) child.stdin.end(input);
    else child.stdin.end();
  });
}

// A project's build/test command line, run through bash like a person would type it.
export function runShell(commandLine, options) {
  return run("bash", ["-c", commandLine], options);
}
