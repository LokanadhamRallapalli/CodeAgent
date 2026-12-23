(function () {
  const vscode = acquireVsCodeApi();
  const $ = id => document.getElementById(id);
  const log = $('log');
  let running = false, thinking = null, state = {}, classPath = null;

  const HELP = {
    full: 'Writes a spec, waits for your approval, builds the code and tests, then reviews the result.',
    spec: 'Writes requirements, user stories and acceptance criteria. No code.',
    build: 'Creates a working app with tests.',
    change: 'Adds the use case to the code in this folder.',
    bdd: 'Writes Gherkin scenarios and step code for what the app already does. Reports bugs instead of changing your code.',
    microservice: 'Creates a .NET 10 web API that sends and receives your class through Kafka with Avro, with tests and Docker files.',
    avro: 'Creates an Avro schema (.avsc) for a Kafka message, checks it, and compares it with the previous version.',
    review: 'Checks the code against the spec or the text below and writes a report.'
  };
  const T = (goal, people, steps, rules, data) =>
    `Goal: ${goal}\nPeople: ${people}\nSteps: ${steps}\nRules: ${rules}\nData: ${data}\nExceptions: [what can go wrong, and what should happen]`;
  const TEMPLATES = {
    'Approval workflow': T('Requests are approved by the right person before money is spent.', 'requester, manager, finance',
      'submit a request; route it by amount; approve, reject or send back; notify the requester',
      'requests over [amount] need a second approval; nobody approves their own request', 'request, amount, department, status, decision history'),
    'Order tracking': T('Customers and staff can see where an order is.', 'customer, warehouse staff, support',
      'place an order; pack; ship; deliver; view the status history', 'an order can be cancelled only before it ships; customers see only their own orders',
      'order, items, customer, status, tracking number'),
    'Records management': T('Staff keep one accurate list of [customers / assets / suppliers].', 'editor, viewer, administrator',
      'create, search, update and archive records', 'required fields are [list]; no duplicates by [field]; every change is logged', '[fields and types]'),
    'Booking and scheduling': T('People can reserve [rooms / appointments / equipment] without conflicts.', 'customer, staff, administrator',
      'see free times; book; change; cancel', 'no double booking; cancellations close [hours] before the start', 'resource, time slot, person, booking status'),
    'Report or dashboard': T('Managers can see [measure] by [period and group].', 'manager, analyst',
      'choose filters; view totals and trends; export to CSV', 'define exactly how [measure] is calculated; managers see only their own area', '[source tables or files]'),
    'Import and integration': T('Data from [system or file] arrives correctly and on time.', 'operations staff, source system',
      'receive the data; validate; save; report failures', 'bad rows are reported and never stop good rows; importing the same data twice makes no duplicates', '[file format or API]')
  };
  for (const name of Object.keys(TEMPLATES)) $('template').append(new Option(name, name));

  const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text !== undefined) e.textContent = text; return e; };
  const add = node => {
    const near = innerHeight + scrollY >= document.body.scrollHeight - 80;
    log.append(node);
    if (near) scrollTo(0, document.body.scrollHeight);
    return node;
  };
  const button = (text, cls, fn) => { const b = el('button', cls, text); b.type = 'button'; b.onclick = fn; return b; };
  const link = path => button(path, 'link', () => vscode.postMessage({ type: 'open', path }));

  function refresh() {
    $('run').disabled = running || !state.hasFolder;
    $('stop').hidden = !running;
    const avro = $('mode').value === 'avro', service = $('mode').value === 'microservice',
      noKey = (avro && $('language').value === 'csharp') || (service && !$('useCase').value.trim() && !$('spec').value);
    $('styleRow').hidden = avro || $('mode').value === 'bdd';
    $('avroFields').hidden = !avro && !service; $('serviceRow').hidden = !service; $('languageRow').hidden = service;
    $('classLabel').textContent = service ? 'C# class for the message (optional)' : 'Class';
    $('caseLabel').textContent = service ? 'Business use case (optional, uses Claude)' : 'Business use case';
    $('caseFields').hidden = avro;
    $('classPaste').hidden = !!classPath; $('classFile').hidden = !classPath;
    if (classPath) $('classFile').replaceChildren(link(classPath), ' ', button('Paste a class instead', 'link', () => { classPath = null; refresh(); }));
    $('modeHelp').textContent = HELP[$('mode').value];
    const n = $('notice');
    n.replaceChildren();
    n.hidden = state.hasFolder && (state.hasKey || noKey);
    if (!state.hasFolder) n.textContent = 'Open a folder to start. The agent works only inside it.';
    else if (!state.hasKey) n.append('You need a Claude API key. ', button('Set API key', 'link', () => vscode.postMessage({ type: 'setKey' })));
  }
  function save() { vscode.setState({ mode: $('mode').value, style: $('style').value, useCase: $('useCase').value }); }

  const saved = vscode.getState();
  if (saved) { $('mode').value = saved.mode; $('useCase').value = saved.useCase; $('style').value = saved.style || 'standard'; }
  $('mode').onchange = () => { refresh(); save(); };
  $('style').onchange = save;
  $('language').onchange = refresh;
  $('useCase').oninput = () => { save(); refresh(); };
  $('spec').onchange = refresh;
  $('template').onchange = e => {
    const text = TEMPLATES[e.target.value];
    e.target.value = '';
    if (!text) return;
    const box = $('useCase');
    box.value = box.value.trim() ? box.value.trimEnd() + '\n\n' + text : text; // never overwrite what was typed
    save(); box.focus();
  };
  $('form').onsubmit = e => {
    e.preventDefault();
    if (running) return;
    const useCase = $('useCase').value.trim(), specPath = $('spec').value;
    if (classPath && !/\.cs$/i.test(classPath) && $('mode').value === 'microservice') { log.replaceChildren(el('p', 'error', 'A microservice needs a C# class.')); return; }
    log.replaceChildren(); $('approvals').replaceChildren();
    if ($('mode').value === 'avro') {
      const code = $('classText').value;
      if (!classPath && !code.trim()) { add(el('p', 'error', 'Paste a class first, or right-click its file in the Explorer.')); return; }
      running = true; refresh();
      vscode.postMessage({ type: 'run', mode: 'avro', language: $('language').value, classPath, useCase: classPath ? '' : code, className: $('className').value, avroNamespace: $('avroNamespace').value });
      return;
    }
    if ($('mode').value === 'microservice') {
      running = true; refresh();
      vscode.postMessage({ type: 'run', mode: 'microservice', serviceName: $('serviceName').value, classPath, classText: classPath ? '' : $('classText').value,
        className: $('className').value, avroNamespace: $('avroNamespace').value, useCase, specPath, bdd: $('style').value === 'bdd' });
      return;
    }
    if (!useCase && !specPath) { add(el('p', 'error', 'Describe a use case or choose a spec first.')); return; }
    running = true; refresh();
    vscode.postMessage({ type: 'run', mode: $('mode').value, useCase, specPath, bdd: $('mode').value === 'bdd' || $('style').value === 'bdd' });
  };
  $('stop').onclick = () => vscode.postMessage({ type: 'stop' });

  const TOOLS = { list_files: 'Looking through', read_file: 'Reading', search_code: 'Searching for', write_file: 'Writing', edit_file: 'Editing', run_command: 'Command:', check_coverage: 'Checking tests against', generate_avro_schema: 'Generating an Avro schema from' };
  const STAGES = { spec: 'Writing the spec', build: 'Building', change: 'Changing the code', bdd: 'Adding BDD tests', avro: 'Creating the Avro schema', scaffold: 'Creating the microservice', microservice: 'Adding the use case', review: 'Reviewing' };

  function approval(m) {
    const card = el('div', 'card');
    const send = decision => { card.remove(); vscode.postMessage({ type: 'answer', id: m.id, decision }); };
    const row = el('div', 'row');
    if (m.kind === 'write') {
      card.append(el('p', '', m.isNew ? 'Create this file?' : 'Apply this change?'),
        button(m.path, 'link', () => vscode.postMessage({ type: 'showDiff', id: m.id })));
      if (m.note) card.append(el('p', m.risky ? 'warn' : 'hint', m.note));
      row.append(button('Apply', '', () => send('approve')), button('Apply all in this run', 'secondary', () => send('approveAll')), button('Reject', 'secondary', () => send('reject')));
    } else if (m.kind === 'files') {
      card.append(el('p', '', `Create these ${m.files.length} files in ${m.path}?`));
      const list = el('div', 'files');
      m.files.forEach((f, index) => list.append(button(f.slice(m.path.length + 1), 'link', () => vscode.postMessage({ type: 'showDiff', id: m.id, index }))));
      card.append(list);
      row.append(button('Create all', '', () => send('approve')), button('Cancel', 'secondary', () => send('reject')));
    } else if (m.kind === 'command') {
      card.append(el('p', '', 'Run this command?'), el('pre', '', m.command), el('p', 'hint', m.reason));
      row.append(button('Run once', '', () => send('approve')), button('Always run this exact command', 'secondary', () => send('approveAll')), button("Don't run", 'secondary', () => send('reject')));
    } else {
      card.append(el('p', '', 'Is the spec right? You can edit it before you continue.'), link(m.path));
      row.append(button('Build from this spec', '', () => send('approve')), button('Stop here', 'secondary', () => send('reject')));
    }
    card.append(row);
    $('approvals').append(card);
    card.scrollIntoView({ block: 'end' });
  }

  addEventListener('message', ({ data: m }) => {
    if (!['state', 'draft', 'classFile'].includes(m.type)) { thinking?.remove(); thinking = null; }
    switch (m.type) {
      case 'state': {
        state = m; running = m.running;
        const keep = $('spec').value;
        $('spec').replaceChildren(new Option('None: use the text below', ''), ...m.specs.map(s => new Option(s, s)));
        if (m.specs.includes(keep)) $('spec').value = keep;
        refresh(); break;
      }
      case 'draft': $('useCase').value = m.text; save(); break;
      case 'classFile':
        if ($('mode').value !== 'microservice' || m.language !== 'csharp') $('mode').value = 'avro';
        $('language').value = m.language; $('className').value = ''; classPath = m.path;
        save(); refresh(); break;
      case 'stage': add(el('h2', '', STAGES[m.stage])); break;
      case 'thinking': thinking = add(el('p', 'thinking', 'Thinking…')); break;
      case 'text': add(el('p', 'text', m.text)); break;
      case 'log': add(el('p', 'step', m.text)); break;
      case 'tool': add(el('p', 'step', `${TOOLS[m.name] || m.name} ${m.detail === '.' ? 'the workspace' : m.detail}`)); break;
      case 'toolError': add(el('p', 'step', 'Not done: ' + m.text)); break;
      case 'file': break;
      case 'command': {
        const d = el('details'); d.open = m.exitCode !== 0;
        d.append(el('summary', m.exitCode ? 'error' : '', m.exitCode ? `Command failed (exit code ${m.exitCode})` : 'Command finished'), el('pre', '', m.output || '(no output)'));
        add(d); break;
      }
      case 'approval': approval(m); break;
      case 'done': {
        add(el('h2', '', m.text));
        const c = m.coverage;
        if (c && c.total) add(el('p', c.missing.length ? 'error' : '', `${c.covered} of ${c.total} acceptance criteria ${c.bdd ? 'have a tagged BDD scenario' : 'are named in tests'}.` + (c.missing.length ? ` Missing: ${c.missing.join(', ')}` : '')));
        if (m.files.length) { const ul = el('ul'); for (const f of m.files) { const li = el('li'); li.append(link(f)); ul.append(li); } add(ul); }
        if (m.inputTokens) add(el('p', 'hint', `Tokens: ${m.inputTokens.toLocaleString()} in, ${m.outputTokens.toLocaleString()} out`));
        break;
      }
      case 'stopped': add(el('p', '', 'Stopped. Changes you already applied were kept.')); break;
      case 'error': add(el('p', 'error', m.text)); break;
      case 'ended': running = false; $('approvals').replaceChildren(); refresh(); break;
    }
  });
  refresh();
  vscode.postMessage({ type: 'ready' });
})();
