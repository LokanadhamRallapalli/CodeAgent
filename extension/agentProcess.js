'use strict';
const { spawn } = require('child_process');
const { EventEmitter } = require('events');
const readline = require('readline');

/** Runs the C# agent and exchanges one JSON message per line with it. */
class AgentProcess extends EventEmitter {
  constructor(dotnet, dll) { super(); this.dotnet = dotnet; this.dll = dll; this.finished = false; }

  start(request) {
    let stderr = '', sawEnd = false;
    this.child = spawn(this.dotnet, [this.dll], { stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true });
    const end = problem => { if (!this.finished) { this.finished = true; this.emit('end', problem); } };
    this.child.on('error', e => end(e.code === 'ENOENT'
      ? 'The dotnet command was not found. Install .NET 10 from https://dotnet.microsoft.com/download, then restart VS Code.'
      : 'Could not start the agent: ' + e.message));
    this.child.stdin.on('error', () => {}); // the process may already be gone
    this.child.stderr.on('data', d => { stderr = (stderr + d).slice(-2000); });
    readline.createInterface({ input: this.child.stdout }).on('line', line => {
      let message;
      try { message = JSON.parse(line); } catch { return; }
      if (['done', 'error', 'stopped'].includes(message.type)) sawEnd = true;
      this.emit('message', message);
    });
    this.child.on('close', code => end(sawEnd || this.killed ? undefined
      : /framework|install or update \.NET/i.test(stderr)
        ? 'The agent needs .NET 10 or later. Install it from https://dotnet.microsoft.com/download.'
        : `The agent stopped unexpectedly (code ${code}). ${stderr.trim()}`));
    this.send(request);
  }

  send(message) { if (this.child?.stdin.writable) this.child.stdin.write(JSON.stringify(message) + '\n'); }

  /** Closing stdin makes the agent cancel its work, stop any running command, and exit. */
  stop() { this.killed = true; this.child?.stdin.end(); }
}

module.exports = { AgentProcess };
