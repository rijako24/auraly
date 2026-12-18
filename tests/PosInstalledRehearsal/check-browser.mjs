import { readFile, writeFile } from "node:fs/promises";
import { setTimeout } from "node:timers/promises";

const [expectedPath, webPort, edgePort, phase, beforePath] = process.argv.slice(2);
const expected = JSON.parse(await readFile(expectedPath, "utf8"));
const webOrigin = "http://127.0.0.1:" + webPort;
const edgeUrl = "http://127.0.0.1:" + edgePort + "/edge/v1";

async function waitFor(description, check, timeout = 30_000) {
  const deadline = performance.now() + timeout;
  do {
    const result = await check();
    if (result) return result;
    await setTimeout(300);
  } while (performance.now() < deadline);
  throw new Error(description);
}

const tab = await waitFor("La ventana instalada no abrió su login local.", async () => {
  try {
    const response = await fetch("http://127.0.0.1:49177/json/list", { signal: AbortSignal.timeout(1500) });
    if (!response.ok) return null;
    return (await response.json()).find(entry => entry.type === "page" && entry.url.startsWith(webOrigin + "/login"));
  } catch {
    return null;
  }
}, 65_000);
const socket = new WebSocket(tab.webSocketDebuggerUrl);
let id = 0;
const pending = new Map();
socket.addEventListener("message", event => {
  const reply = JSON.parse(event.data);
  const handler = pending.get(reply.id);
  if (!handler) return;
  pending.delete(reply.id);
  handler(reply);
});
await new Promise((resolve, reject) => {
  socket.addEventListener("open", resolve, { once: true });
  socket.addEventListener("error", () => reject(new Error("No abrió el canal de prueba de WebView2.")), { once: true });
});

function evaluate(expression) {
  return new Promise((resolve, reject) => {
    const request = ++id;
    const expiry = globalThis.setTimeout(() => {
      pending.delete(request);
      reject(new Error("La ventana instalada no respondió a la comprobación."));
    }, 4500);
    pending.set(request, reply => {
      clearTimeout(expiry);
      if (reply.error || reply.result.exceptionDetails) return resolve(null);
      resolve(reply.result.result.value);
    });
    socket.send(JSON.stringify({ id: request, method: "Runtime.evaluate", params: {
      expression, awaitPromise: true, returnByValue: true,
    } }));
  });
}

function edgeRequest(path, body) {
  const request = body ? { method: "POST", body: JSON.stringify(body) } : { method: "GET" };
  return evaluate(
    "(async () => { const request = " + JSON.stringify(request) + ";" +
    "request.headers = {'X-Auraly-Edge-Session': sessionStorage.getItem('auraly.pos.edge-token') || ''," +
    "'X-Auraly-User-Session': localStorage.getItem('auraly.pos.user-session') || '' };" +
    "if (request.body) request.headers['Content-Type'] = 'application/json';" +
    "const response = await fetch(" + JSON.stringify(edgeUrl + path) + ", request);" +
    "return response.ok ? await response.json() : null; })()"
  );
}

try {
  await waitFor("El login instalado no reconoció el equipo ficticio enrolado.", () => evaluate(
    "document.body.innerText.includes('Equipo preparado') && document.querySelector('#username:not(:disabled)') !== null"
  ));
  await evaluate("(() => { const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;" +
    "for (const [id, value] of [['#username', 'cashier'], ['#password', 'Qa-Local-Cashier-42']]) {" +
    "const input = document.querySelector(id); set.call(input, value); input.dispatchEvent(new Event('input', { bubbles: true })); } return true; })()");
  await evaluate("document.querySelector('button[type=submit]').click()");
  await waitFor("El login local no abrió el punto de venta.", () => evaluate(
    "location.pathname === '/pos' && document.querySelector('#pos-scanner:not(:disabled)') !== null"
  ));
  const health = await waitFor("Desktop no abrió un turno local.", async () => {
    const value = await edgeRequest("/health");
    return value?.workSessionId && value.workSessionId !== "00000000-0000-0000-0000-000000000000" ? value : null;
  });
  if (health.serverConnected !== false || !health.identityReady ||
      health.deviceId !== expected.device || health.costCenterId !== expected.center) {
    throw new Error("El equipo o el centro no se recuperaron en modo local.");
  }
  if (phase === "before") {
    const capture = await edgeRequest("/capture", { value: "770123", quantity: 1 });
    if (!capture) throw new Error("La caja anterior no guardó el producto en el borrador.");
  }
  const draft = await edgeRequest("/drafts/active");
  if (draft?.lines?.length !== 1 || !draft.draftId?.value) throw new Error("No quedó un borrador con el producto de prueba.");
  const state = { turn: health.workSessionId, draft: draft.draftId.value, lines: draft.lines.length };
  if (phase === "before") {
    await writeFile(beforePath, JSON.stringify(state));
    console.log(JSON.stringify({ version: "RC92", enrolled: true, offlineLogin: true, openShift: true, draftWithLine: true }));
  } else {
    const before = JSON.parse(await readFile(beforePath, "utf8"));
    if (before.turn !== state.turn) throw new Error("La actualización no conservó el mismo turno.");
    if (before.draft !== state.draft || before.lines !== state.lines) {
      throw new Error("La actualización no conservó el mismo borrador.");
    }
    console.log(JSON.stringify({ from: "RC92", to: "RC101", offlineLogin: true, enrollmentPreserved: true, centerPreserved: true, shiftPreserved: true, draftPreserved: true }));
  }
} finally {
  socket.close();
}
