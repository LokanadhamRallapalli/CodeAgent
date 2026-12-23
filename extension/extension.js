'use strict';
const vscode = require('vscode');
const path = require('path');
const crypto = require('crypto');
const { AgentProcess } = require('./agentProcess');

const SCHEME = 'use-case-coder';
const KEY = 'useCaseCoder.apiKey';

class Panel {
  constructor(context) {
    this.context = context;
    this.agent = null;
    this.previews = new Map();
    this.pending = new Map();
  }

  provideTextDocumentContent(uri) { return this.previews.get(uri.query) ?? ''; }

  resolveWebviewView(view) {
    this.view = view;
    const media = vscode.Uri.joinPath(this.context.extensionUri, 'media');
    view.webview.options = { enableScripts: true, localResourceRoots: [media] };
    const file = name => view.webview.asWebviewUri(vscode.Uri.joinPath(media, name));
    const nonce = crypto.randomBytes(16).toString('hex');
    view.webview.html = require('./html')({ csp: view.webview.cspSource, nonce, css: file('main.css'), js: file('main.js') });
    view.webview.onDidReceiveMessage(m => this.onMessage(m).catch(e => this.post({ type: 'error', text: e.message })));
    view.onDidDispose(() => { this.view = undefined; this.ready = false; });
  }

  post(message) { this.view?.webview.postMessage(message); }

  async onMessage(m) {
    switch (m.type) {
      case 'ready': this.ready = true; return this.sendState();
      case 'run': return this.run(m);
      case 'stop': this.agent?.send({ method: 'cancel' }); return;
      case 'answer': return this.answer(m.id, m.decision);
      case 'showDiff': return this.showDiff(this.pending.get(m.id), m.index);
      case 'open': return this.open(m.path);
      case 'setKey': await setKey(this.context); return this.sendState();
    }
  }

  async sendState() {
    const specs = await vscode.workspace.findFiles('docs/use-cases/*.md', undefined, 200);
    const root = vscode.workspace.workspaceFolders?.[0];
    this.post({
      type: 'state',
      hasFolder: !!root,
      hasKey: !!(await this.context.secrets.get(KEY)),
      running: !!this.agent,
      specs: root ? specs.filter(u => u.toString().startsWith(root.uri.toString() + '/'))
        .map(u => path.relative(root.uri.fsPath, u.fsPath).replace(/\\/g, '/')).sort() : []
    });
    if (this.classFile) { this.post({ type: 'classFile', ...this.classFile }); this.classFile = undefined; }
    if (this.draft !== undefined) { this.post({ type: 'draft', text: this.draft }); this.draft = undefined; }
  }

  async run(m) {
    if (this.agent || this.starting) return;
    this.starting = true;
    try {
      const root = vscode.workspace.workspaceFolders?.[0];
      if (!root) throw new Error('Open a folder first.');
      const needsKey = !(m.mode === 'avro' && m.language === 'csharp') // these are generated without a model
        && !(m.mode === 'microservice' && !m.useCase && !m.specPath);
      const apiKey = needsKey ? await this.context.secrets.get(KEY) || await setKey(this.context) : '';
      if (needsKey && !apiKey) throw new Error('Set an API key to run the agent.');
      // The agent reads and writes files on disk, so unsaved work must be there first.
      if (!await vscode.workspace.saveAll(false)) throw new Error('Save your open files first.');
      const c = vscode.workspace.getConfiguration('useCaseCoder');
      const baseUrl = c.get('apiBaseUrl');
      if (!/^https:\/\//.test(baseUrl) && !/^http:\/\/(localhost|127\.0\.0\.1)(:|\/|$)/.test(baseUrl))
        throw new Error('The API address must start with https://.');

      const agent = new AgentProcess(c.get('dotnetPath'), path.join(this.context.extensionPath, 'agent', 'UseCaseAgent.dll'));
      this.agent = agent;
      agent.on('message', msg => this.onAgent(msg));
      agent.on('end', problem => {
        this.agent = null;
        this.pending.clear();
        this.previews.clear();
        if (problem) this.post({ type: 'error', text: problem });
        this.post({ type: 'ended' });
        this.sendState();
      });
      agent.start({
        method: 'run', workspace: root.uri.fsPath, mode: m.mode, useCase: m.useCase, specPath: m.specPath || null, bdd: m.bdd === true,
        language: m.language, classPath: m.classPath, className: m.className, avroNamespace: m.avroNamespace,
        serviceName: m.serviceName, classText: m.classText,
        apiKey, baseUrl, model: c.get('model'), maxTurns: c.get('maxTurns'), commandTimeout: c.get('commandTimeoutSeconds')
      });
    } catch (e) {
      this.post({ type: 'error', text: e.message });
      this.post({ type: 'ended' });
    } finally { this.starting = false; }
  }

  async onAgent(msg) {
    if (msg.type === 'approval') {
      this.pending.set(msg.id, msg);
      const { before, after, ...light } = msg;
      if (light.files) light.files = light.files.map(f => f.path);
      this.post(light);
      try {
        if (msg.kind === 'write') await this.showDiff(msg);
        if (msg.kind === 'spec') await this.open(msg.path);
      } catch (e) { this.post({ type: 'log', text: 'Could not open the preview: ' + e.message }); }
      if (!this.view?.visible) {
        const pick = await vscode.window.showInformationMessage('Use Case Coder needs your approval.', 'Show');
        if (pick) vscode.commands.executeCommand('useCaseCoder.panel.focus');
      }
      return;
    }
    this.post(msg);
  }

  async showDiff(msg, index) {
    if (msg?.files) msg = msg.files[index] && { ...msg.files[index], id: `${msg.id}.${index}`, before: '', isNew: true };
    if (!msg) return;
    const side = (name, text) => {
      this.previews.set(`${msg.id}-${name}`, text);
      return vscode.Uri.from({ scheme: SCHEME, path: '/' + msg.path, query: `${msg.id}-${name}` });
    };
    await vscode.commands.executeCommand('vscode.diff', side('before', msg.before), side('after', msg.after),
      `${path.basename(msg.path)} (${msg.isNew ? 'new file' : 'proposed change'})`, { preview: true, preserveFocus: true });
  }

  async answer(id, decision) {
    const msg = this.pending.get(id);
    if (!msg) return;
    // An edited spec must be saved before the agent reads it.
    if (msg.kind === 'spec' && decision === 'approve') await vscode.workspace.saveAll(false);
    this.pending.delete(id);
    this.agent?.send({ method: 'answer', id, decision });
    const tabs = vscode.window.tabGroups.all.flatMap(g => g.tabs)
      .filter(t => t.input?.modified?.scheme === SCHEME && [`${id}-after`].concat((msg.files ?? []).map((_, i) => `${id}.${i}-after`)).includes(t.input.modified.query));
    if (tabs.length) await vscode.window.tabGroups.close(tabs);
  }

  async open(relative) {
    const root = vscode.workspace.workspaceFolders?.[0];
    if (!root || typeof relative !== 'string' || relative.split(/[\\/]/).includes('..')) return;
    await vscode.window.showTextDocument(vscode.Uri.joinPath(root.uri, relative), { preview: true });
  }

  async useSelection() {
    const editor = vscode.window.activeTextEditor;
    if (!editor || editor.selection.isEmpty) return;
    const text = editor.document.getText(editor.selection);
    this.draft = text;
    await vscode.commands.executeCommand('useCaseCoder.panel.focus');
    if (this.ready) await this.sendState(); // otherwise the panel asks for it when it loads
  }

  async avroFromFile(uri) {
    uri ??= vscode.window.activeTextEditor?.document.uri;
    const root = vscode.workspace.workspaceFolders?.[0];
    if (!uri || !root || !uri.toString().startsWith(root.uri.toString() + '/')) {
      vscode.window.showWarningMessage('Choose a class file inside the first open folder.');
      return;
    }
    this.classFile = {
      path: path.relative(root.uri.fsPath, uri.fsPath).replace(/\\/g, '/'),
      language: /\.cs$/i.test(uri.fsPath) ? 'csharp' : 'other'
    };
    await vscode.commands.executeCommand('useCaseCoder.panel.focus');
    if (this.ready) await this.sendState();
  }

  dispose() { this.agent?.stop(); }
}

async function setKey(context) {
  const key = await vscode.window.showInputBox({
    title: 'Claude API key', password: true, ignoreFocusOut: true,
    prompt: 'Create one in the Claude Console. It is kept in VS Code secret storage.',
    validateInput: v => v.trim() ? undefined : 'Enter a key.'
  });
  if (!key) return undefined;
  await context.secrets.store(KEY, key.trim());
  return key.trim();
}

function activate(context) {
  const panel = new Panel(context);
  context.subscriptions.push(panel,
    vscode.window.registerWebviewViewProvider('useCaseCoder.panel', panel, { webviewOptions: { retainContextWhenHidden: true } }),
    vscode.workspace.registerTextDocumentContentProvider(SCHEME, panel),
    vscode.commands.registerCommand('useCaseCoder.setKey', async () => { await setKey(context); await panel.sendState(); }),
    vscode.commands.registerCommand('useCaseCoder.clearKey', async () => { await context.secrets.delete(KEY); await panel.sendState(); }),
    vscode.commands.registerCommand('useCaseCoder.avroSchema', uri => panel.avroFromFile(uri)),
    vscode.commands.registerCommand('useCaseCoder.useSelection', () => panel.useSelection()));
  return { panel };
}

module.exports = { activate, deactivate() {} };
