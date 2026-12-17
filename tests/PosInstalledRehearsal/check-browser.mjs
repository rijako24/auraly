import { readFile } from "node:fs/promises";
import { setTimeout } from "node:timers/promises";

const [expectedPath, webPort, edgePort] = process.argv.slice(2);
const expected = JSON.parse(await readFile(expectedPath, "utf8"));
const webOrigin = "http://127.0.0.1:" + webPort;
const edgeUrl = "http://127.0.0.1:" + edgePort + "/edge/v1/health";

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
  const footprint = await waitFor("No se pudo leer el estado local de la caja desde Desktop.", () => evaluate(
    "(async () => { const response = await fetch(" + JSON.stringify(edgeUrl) + ", { headers: {" +
    "'X-Auraly-Edge-Session': sessionStorage.getItem('auraly.pos.edge-token') || ''," +
    "'X-Auraly-User-Session': localStorage.getItem('auraly.pos.user-session') || '' }});" +
    "if (!response.ok) return null; const health = await response.json();" +
    "return { connected: health.serverConnected, identity: health.identityReady, device: health.deviceId," +
    "center: health.costCenterId, turn: health.workSessionId }; })()"
  ));
  if (footprint.connected !== false || !footprint.identity || footprint.device !== expected.device ||
      footprint.center !== expected.center || !footprint.turn || footprint.turn === "00000000-0000-0000-0000-000000000000") {
    throw new Error("El equipo, centro o turno no se recuperaron en modo local.");
  }
  console.log(JSON.stringify({ installedDesktop: true, offlineLogin: true, enrollmentPreserved: true, centerPreserved: true, shiftOpened: true }));
} finally {
  socket.close();
}
