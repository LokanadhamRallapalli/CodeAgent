'use strict';
// Builds the C# agent and copies it into the extension.
const { execFileSync } = require('child_process');
const fs = require('fs'), path = require('path');
const agent = path.join(__dirname, '..', 'agent'), out = path.join(agent, 'bin', 'Release', 'net10.0'), target = path.join(__dirname, 'agent');
execFileSync('dotnet', ['build', agent, '-c', 'Release'], { stdio: 'inherit' });
fs.mkdirSync(target, { recursive: true });
for (const file of fs.readdirSync(out).filter(f => /\.(dll|deps\.json|runtimeconfig\.json)$/.test(f))) fs.copyFileSync(path.join(out, file), path.join(target, file));
console.log('Copied the agent to extension/agent.');
