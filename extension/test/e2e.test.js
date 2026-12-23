'use strict';
// Runs the real extension code and the real C# agent, with a stand-in for the VS Code API and a scripted Claude API.
const test = require('node:test');
const assert = require('node:assert');
const http = require('http'), fs = require('fs'), os = require('os'), path = require('path'), Module = require('module');

const CSPROJ = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>';
const CODE = 'static class Rules { public static bool NeedsManager(decimal amount) => amount > 5000m; }';
const TESTS = 'static class T { static bool INV_AC_1_Over_limit_needs_manager() => Rules.NeedsManager(5000.01m);\nstatic bool INV_AC_2_At_limit_does_not() => !Rules.NeedsManager(5000m);\nstatic int Main() { var ok = INV_AC_1_Over_limit_needs_manager() && INV_AC_2_At_limit_does_not(); System.Console.WriteLine(ok ? "2 passed" : "failed"); return ok ? 0 : 1; } }';
const say = t => ({ stop_reason: 'end_turn', content: [{ type: 'text', text: t }], usage: { input_tokens: 10, output_tokens: 5 } });
let n = 0;
const use = (...calls) => ({ stop_reason: 'tool_use', content: [{ type: 'thinking', thinking: '', signature: 'sig' }, ...calls.map(([name, input]) => ({ type: 'tool_use', id: 't' + ++n, name, input }))], usage: { input_tokens: 10, output_tokens: 5 } });
const script = () => [
  use(['list_files', { path: '.' }]),
  use(['write_file', { path: 'docs/use-cases/invoices.md', content: '# Invoices\nINV-AC-1 over limit\nINV-AC-2 at limit\n' }]),
  say('Spec ready.'),
  use(['write_file', { path: 'App.csproj', content: CSPROJ }], ['write_file', { path: 'src/Rules.cs', content: CODE }], ['write_file', { path: 'tests/RulesTests.cs', content: TESTS }]),
  use(['run_command', { command: 'dotnet run', reason: 'Build the app and run its tests.' }]),
  say('Built.'),
  use(['check_coverage', { spec_path: 'docs/use-cases/invoices.md' }], ['read_file', { path: 'src/Rules.cs' }]),
  use(['write_file', { path: 'docs/reviews/invoices.md', content: 'Met' }]),
  say('Reviewed.')
];

async function setup(replies) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'ucc-')), requests = [];
  const server = http.createServer((q, r) => { let b = ''; q.on('data', d => b += d).on('end', () => { requests.push({ headers: q.headers, body: JSON.parse(b) }); const x = replies.shift(); if (x) r.end(JSON.stringify(x)); }); });
  await new Promise(r => server.listen(0, '127.0.0.1', r));
  const settings = { apiBaseUrl: `http://127.0.0.1:${server.address().port}`, dotnetPath: 'dotnet', model: 'm', maxTurns: 20, commandTimeoutSeconds: 120 };
  const posted = [], diffs = [], waiting = [];
  const uri = p => ({ fsPath: p, toString: () => 'file://' + p });
  const vscode = {
    Uri: { joinPath: (u, ...p) => uri(path.join(u.fsPath, ...p)), from: o => o },
    workspace: { workspaceFolders: [{ uri: uri(dir) }], findFiles: async () => [], saveAll: async () => true, getConfiguration: () => ({ get: k => settings[k] }), registerTextDocumentContentProvider: () => ({}) },
    window: { registerWebviewViewProvider: () => ({}), showTextDocument: async () => {}, showInformationMessage: async () => {}, tabGroups: { all: [], close: async () => {} } },
    commands: { registerCommand: () => ({}), executeCommand: async (...a) => { diffs.push(a); } }
  };
  const load = Module._load;
  Module._load = function (id, ...rest) { return id === 'vscode' ? vscode : load.call(this, id, ...rest); };
  delete require.cache[require.resolve('../extension')];
  const { panel } = require('../extension').activate({ subscriptions: [], extensionPath: path.join(__dirname, '..'), extensionUri: uri(path.join(__dirname, '..')), secrets: { get: async () => 'sk-test' } });
  Module._load = load;
  let receive;
  panel.resolveWebviewView({ visible: true, webview: { asWebviewUri: u => u, cspSource: 'x', postMessage: m => { posted.push(m); waiting.forEach(f => f(m)); }, onDidReceiveMessage: f => { receive = f; } }, onDidDispose() {} });
  const until = type => new Promise(r => waiting.push(m => m.type === type && r(m)));
  return { dir, posted, requests, diffs, receive: m => receive(m), until, onPost: f => waiting.push(f), panel, close: () => { panel.dispose(); server.closeAllConnections(); server.close(); fs.rmSync(dir, { recursive: true, force: true }); } };
}

test('full run writes a spec, builds and runs a real app, and reviews it', async t => {
  const s = await setup(script()); t.after(s.close);
  const asked = [];
  s.onPost(m => { if (m.type === 'approval') { asked.push(m.kind); assert.ok(!('after' in m)); setTimeout(() => s.receive({ type: 'answer', id: m.id, decision: m.kind === 'write' ? 'approveAll' : 'approve' }), 20); } });
  const ended = s.until('ended');
  s.receive({ type: 'run', mode: 'full', useCase: 'Invoices over $5,000 need a manager.', specPath: '' });
  await ended;
  assert.deepEqual(s.posted.filter(m => m.type === 'error'), []);
  assert.deepEqual(asked, ['write', 'spec', 'command']);
  assert.match(s.posted.find(m => m.type === 'command').output, /2 passed/);
  const done = s.posted.find(m => m.type === 'done');
  assert.deepEqual([done.coverage.covered, done.coverage.total], [2, 2]);
  assert.equal(done.files.length, 5);
  assert.ok(s.diffs.some(d => d[0] === 'vscode.diff'));
  assert.equal(s.requests[0].headers['x-api-key'], 'sk-test');
  // Thinking blocks go back unchanged, and every tool call has its result next.
  const second = s.requests[1].body.messages;
  assert.deepEqual(second[1].content[0], { type: 'thinking', thinking: '', signature: 'sig' });
  assert.equal(second[2].content[0].tool_use_id, second[1].content[1].id);
  assert.ok(!s.requests[0].body.tools.some(x => x.name === 'run_command'));
});

test('stop ends a run that is waiting for the model', async t => {
  const s = await setup([]); t.after(s.close);
  const thinking = s.until('thinking'), ended = s.until('ended');
  s.receive({ type: 'run', mode: 'spec', useCase: 'x' });
  await thinking; s.receive({ type: 'stop' }); await ended;
  assert.ok(s.posted.some(m => m.type === 'stopped'));
});

// Needs a folder where `npm i @cucumber/cucumber` was run: CUCUMBER_DIR=/path node --test test/*.test.js
test('BDD run adds scenarios that really run in Cucumber', { skip: !process.env.CUCUMBER_DIR }, async t => {
  const feature = 'Feature: Invoices\n  @INV-AC-1\n  Scenario Outline: Large invoices need a manager\n    Given an invoice for <amount>\n    Then it goes to "<who>"\n\n    Examples:\n      | amount  | who     |\n      | 5000.00 | finance |\n      | 5000.01 | manager |\n';
  const steps = "const { Given, Then } = require('@cucumber/cucumber');\nGiven('an invoice for {float}', function (a) { this.a = a; });\nThen('it goes to {string}', function (w) { require('assert').equal(this.a > 5000 ? 'manager' : 'finance', w); });\n";
  const s = await setup([
    use(['write_file', { path: 'features/invoices.feature', content: feature }], ['write_file', { path: 'features/steps.js', content: steps }]),
    use(['run_command', { command: 'node node_modules/@cucumber/cucumber/bin/cucumber.js', reason: 'Run the scenarios.' }]),
    say('Done.')
  ]); t.after(s.close);
  fs.cpSync(path.join(process.env.CUCUMBER_DIR, 'node_modules'), path.join(s.dir, 'node_modules'), { recursive: true });
  fs.mkdirSync(path.join(s.dir, 'docs/use-cases'), { recursive: true });
  fs.writeFileSync(path.join(s.dir, 'docs/use-cases/a.md'), '@INV-AC-1');
  s.onPost(m => { if (m.type === 'approval') setTimeout(() => s.receive({ type: 'answer', id: m.id, decision: 'approve' }), 5); });
  const ended = s.until('ended');
  s.receive({ type: 'run', mode: 'bdd', useCase: '', specPath: 'docs/use-cases/a.md' });
  await ended;
  const run = s.posted.find(m => m.type === 'command');
  assert.equal(run.exitCode, 0, run.output);
  assert.match(run.output, /2 scenarios \(2 passed\)/);
  assert.deepEqual(s.posted.find(m => m.type === 'done').coverage, { spec: 'docs/use-cases/a.md', covered: 1, total: 1, bdd: true, missing: [] });
  assert.match(s.requests[0].body.system[0].text, /Test style: BDD/);
});

test('C# class becomes an Avro schema without calling the API', async t => {
  const s = await setup([]); t.after(s.close);
  fs.writeFileSync(path.join(s.dir, 'Order.cs'), 'namespace Shop; public record Order(Guid Id, int Count);');
  await s.panel.avroFromFile({ fsPath: path.join(s.dir, 'Order.cs'), toString: () => 'file://' + s.dir + '/Order.cs' });
  s.receive({ type: 'ready' });
  const file = await s.until('classFile');
  assert.deepEqual(file, { type: 'classFile', path: 'Order.cs', language: 'csharp' });
  s.onPost(m => { if (m.type === 'approval') setTimeout(() => s.receive({ type: 'answer', id: m.id, decision: 'approve' }), 5); });
  const ended = s.until('ended');
  s.receive({ type: 'run', mode: 'avro', language: 'csharp', classPath: file.path, useCase: '', className: '', avroNamespace: '' });
  await ended;
  assert.deepEqual(s.posted.filter(m => m.type === 'error'), []);
  assert.equal(JSON.parse(fs.readFileSync(path.join(s.dir, 'schemas/Shop.Order.avsc'))).fields[0].type.logicalType, 'uuid');
  assert.equal(s.requests.length, 0);
});

test('other languages go through the model and the same checks', async t => {
  const schema = type => JSON.stringify({ type: 'record', name: 'Order', namespace: 'shop', fields: [{ name: 'id', type }] });
  const s = await setup([
    use(['write_file', { path: 'schemas/shop.Order.avsc', content: schema('String') }]),
    use(['write_file', { path: 'schemas/shop.Order.avsc', content: schema('string') }]),
    say('Done.')
  ]); t.after(s.close);
  s.onPost(m => { if (m.type === 'approval') setTimeout(() => s.receive({ type: 'answer', id: m.id, decision: 'approve' }), 5); });
  const ended = s.until('ended');
  s.receive({ type: 'run', mode: 'avro', language: 'other', useCase: 'class Order { String id; }', className: '', avroNamespace: '' });
  await ended;
  assert.match(s.posted.find(m => m.type === 'toolError').text, /unknown type 'String'/);
  assert.equal(s.posted.filter(m => m.type === 'file').length, 1);
  assert.match(s.requests[0].body.messages[0].content[0].text, /<class>/);
});

test('microservice is created after one approval, without the API', async t => {
  const s = await setup([]); t.after(s.close);
  const asked = [];
  s.onPost(m => {
    if (m.type !== 'approval') return;
    asked.push(m.kind);
    if (m.kind === 'files') { assert.equal(typeof m.files[0], 'string'); s.receive({ type: 'showDiff', id: m.id, index: 1 }); }
    setTimeout(() => s.receive({ type: 'answer', id: m.id, decision: m.kind === 'files' ? 'approve' : 'reject' }), 20);
  });
  const ended = s.until('ended');
  s.receive({ type: 'run', mode: 'microservice', serviceName: 'OrderService', classText: 'public record Order(Guid Id, decimal Total);', useCase: '', specPath: '' });
  await ended;
  assert.deepEqual(s.posted.filter(m => m.type === 'error'), []);
  assert.deepEqual(asked, ['files', 'command']);
  assert.ok(fs.existsSync(path.join(s.dir, 'services/OrderService/src/OrderService/Contracts/Order.avsc')));
  assert.ok(s.diffs.some(d => d[0] === 'vscode.diff'));
  assert.equal(s.requests.length, 0);
  assert.ok(s.posted.some(m => m.type === 'done'));
});

test('a use case continues in the new microservice', async t => {
  const s = await setup([say('Done.')]); t.after(s.close);
  s.onPost(m => { if (m.type === 'approval') setTimeout(() => s.receive({ type: 'answer', id: m.id, decision: m.kind === 'files' ? 'approve' : 'reject' }), 5); });
  const ended = s.until('ended');
  s.receive({ type: 'run', mode: 'microservice', serviceName: 'OrderService', classText: '', useCase: 'Big orders need approval.', specPath: '' });
  await ended;
  assert.match(s.requests[0].body.messages[0].content[0].text, /services\/OrderService[^]*Big orders/);
  assert.match(s.requests[0].body.system[0].text, /new microservice/);
});
