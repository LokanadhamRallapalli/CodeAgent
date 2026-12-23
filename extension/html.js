'use strict';
module.exports = ({ csp, nonce, css, js }) => `<!DOCTYPE html>
<html lang="en"><head><meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src ${csp}; script-src 'nonce-${nonce}';">
<meta name="viewport" content="width=device-width, initial-scale=1">
<link rel="stylesheet" href="${css}"><title>Use Case Coder</title></head>
<body>
<form id="form">
  <p id="notice" class="notice" hidden></p>
  <label for="mode">What to do</label>
  <select id="mode">
    <option value="full">Full run: spec, code, review</option>
    <option value="spec">Write a spec</option>
    <option value="build">Build an app</option>
    <option value="change">Change existing code</option>
    <option value="bdd">Add BDD tests to existing code</option>
    <option value="microservice">Create a microservice</option>
    <option value="avro">Kafka Avro schema from a class</option>
    <option value="review">Review code against the rules</option>
  </select>
  <p id="modeHelp" class="hint"></p>
  <div id="styleRow">
    <label for="style">Test style</label>
    <select id="style"><option value="standard">Standard tests</option><option value="bdd">BDD: Given / When / Then scenarios</option></select>
  </div>
  <div id="avroFields" hidden>
    <div id="serviceRow">
      <label for="serviceName">Service name</label>
      <input id="serviceName" type="text" spellcheck="false" placeholder="OrderService">
    </div>
    <div id="languageRow">
    <label for="language">Class language</label>
    <select id="language"><option value="csharp">C# (no API key needed)</option><option value="other">Java, Kotlin, TypeScript, Python or other (uses Claude)</option></select>
    </div>
    <p id="classFile" class="notice" hidden></p>
    <div id="classPaste">
      <label id="classLabel" for="classText">Class</label>
      <textarea id="classText" rows="10" spellcheck="false" placeholder="Paste the class here, or right-click its file and choose Generate Kafka Avro Schema."></textarea>
    </div>
    <label for="className">Class name (only if there are several)</label>
    <input id="className" type="text" spellcheck="false">
    <label for="avroNamespace">Avro namespace (optional)</label>
    <input id="avroNamespace" type="text" spellcheck="false" placeholder="Same as the class">
  </div>
  <div id="caseFields">
  <label for="spec">Spec</label>
  <select id="spec"><option value="">None: use the text below</option></select>
  <label for="template">Start from a template</label>
  <select id="template"><option value="">Choose…</option></select>
  <label id="caseLabel" for="useCase">Business use case</label>
  <textarea id="useCase" rows="10" placeholder="Who needs what, and why? Include the rules, limits and exceptions you know."></textarea>
  </div>
  <div class="row"><button id="run" type="submit">Run</button><button id="stop" type="button" class="secondary" hidden>Stop</button></div>
</form>
<div id="log" role="log" aria-live="polite"></div>
<div id="approvals"></div>
<script nonce="${nonce}" src="${js}"></script>
</body></html>`;
