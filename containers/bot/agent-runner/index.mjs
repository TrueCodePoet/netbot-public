#!/usr/bin/env node

import { spawn } from 'child_process';
import { writeFileSync } from 'fs';

const log = (...args) => process.stderr.write(args.join(' ') + '\n');

const runtimeEngine = (process.env.NETBOT_RUNTIME_ENGINE || '').toLowerCase();
const runtimeBridgeMode = (process.env.NETBOT_RUNTIME_BRIDGE_MODE || '').toLowerCase();
const bridgeBinary = '/agent-runtime/netbot-bot-runtime';

function resolveRunnerMode() {
  if (runtimeBridgeMode) {
    return runtimeBridgeMode;
  }

  if (runtimeEngine === 'copilot-sdk') {
    return 'copilot-sdk';
  }

  if (runtimeEngine === 'claude-cli') {
    return 'claude-cli';
  }

  return 'copilot-sdk';
}

function buildErrorResult(message) {
  return JSON.stringify({
    Succeeded: false,
    Result: null,
    NewSessionId: null,
    Error: message,
  }) + '\n';
}

function readStdin() {
  return new Promise(resolve => {
    const chunks = [];
    process.stdin.on('data', chunk => chunks.push(chunk));
    process.stdin.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
  });
}

function writeStatusFactory(request) {
  const statusPath = `/workspace/groups/${request.GroupFolder}/status.json`;
  return (status, busy) => {
    try {
      writeFileSync(statusPath, JSON.stringify({
        folder: request.GroupFolder,
        status,
        busy,
        lastUpdated: new Date().toISOString(),
      }), 'utf8');
    } catch (err) {
      log('[agent-runner] could not write status.json:', err.message);
    }
  };
}

async function runBridgeRuntime(body, writeStatus) {
  return await new Promise(resolve => {
    const child = spawn(bridgeBinary, [], {
      stdio: ['pipe', 'pipe', 'pipe'],
      env: process.env,
    });

    let stderr = '';
    let sawStdout = false;

    child.stdout.on('data', chunk => {
      sawStdout = true;
      process.stdout.write(chunk);
    });

    child.stderr.on('data', chunk => {
      const text = chunk.toString('utf8');
      stderr += text;
      process.stderr.write(text);
    });

    child.on('error', err => {
      writeStatus('idle', false);
      resolve({
        exitCode: 1,
        stdout: buildErrorResult(`Failed to start bot runtime bridge: ${err.message}`),
        passthroughStdout: false,
      });
    });

    child.on('close', code => {
      writeStatus('idle', false);
      if (sawStdout) {
        resolve({
          exitCode: code ?? 0,
          stdout: '',
          passthroughStdout: true,
        });
        return;
      }

      if ((code ?? 1) !== 0) {
        resolve({
          exitCode: code ?? 1,
          stdout: buildErrorResult(`Bot runtime bridge failed (exitCode=${code ?? 1}). ${stderr.trim()}`),
          passthroughStdout: false,
        });
        return;
      }

      resolve({
        exitCode: 0,
        stdout: '',
        passthroughStdout: true,
      });
    });

    child.stdin.end(body);
  });
}

async function runUnsupportedEngine(engineName, writeStatus) {
  writeStatus('idle', false);
  return {
    exitCode: 1,
    stdout: buildErrorResult(`${engineName} runtime bridge is not implemented in agent-runner yet.`),
    passthroughStdout: false,
  };
}

const body = await readStdin();

if (!body.trim()) {
  process.stdout.write(buildErrorResult('Empty request on stdin'));
  process.exit(1);
}

let request;
try {
  request = JSON.parse(body);
} catch (err) {
  process.stdout.write(buildErrorResult(`Failed to parse stdin JSON: ${err.message}`));
  process.exit(1);
}

log(`[agent-runner] groupFolder=${request.GroupFolder} chatJid=${request.ChatJid}`);

const writeStatus = writeStatusFactory(request);
writeStatus('running', true);

const runnerMode = resolveRunnerMode();
const result = runnerMode === 'copilot-sdk'
  ? await runBridgeRuntime(body, writeStatus)
  : runnerMode === 'claude-cli'
    ? await runUnsupportedEngine('Claude CLI', writeStatus)
    : await runUnsupportedEngine(`Unknown runtime bridge mode '${runnerMode}'`, writeStatus);

if (!result.passthroughStdout) {
  process.stdout.write((result.stdout || '').trimEnd() + '\n');
}

log('[agent-runner] done');
process.exit(result.exitCode ?? 0);
