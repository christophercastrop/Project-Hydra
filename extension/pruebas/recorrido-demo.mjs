// Recorrido completo de la demo local en un Chromium real: extensión, portal
// ficticio y aplicación local. No es una prueba de CI: necesita los tres en marcha.
//
//   node extension/herramientas/preparar-demo.mjs
//   node extension/pruebas/recorrido-demo.mjs --codigo <fichero con el código de conexión>
//        [--trabajador "Nombre"] [--veces 20] [--escena dni-distinto] [--capturas <carpeta>] [--visible]
//
// El código se lee de un fichero para que no quede en el historial de la consola.
import { mkdtemp, readFile, rm, mkdir } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, resolve, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { chromium } from 'playwright';

const { values: opciones } = parseArgs({
  options: {
    codigo: { type: 'string' },
    trabajador: { type: 'string', default: '' },
    veces: { type: 'string', default: '1' },
    escena: { type: 'string', default: '' },
    capturas: { type: 'string', default: '' },
    visible: { type: 'boolean', default: false },
  },
});
if (!opciones.codigo) throw new Error('Falta --codigo <fichero>.');

const PORTAL = 'http://localhost:5190/agente';
const TOPE_MS = 180_000;
const raiz = resolve(dirname(fileURLToPath(import.meta.url)), '../..');
const extension = join(raiz, 'extension/herramientas/demo-local');
const codigo = (await readFile(opciones.codigo, 'utf8')).trim();
if (opciones.capturas) await mkdir(opciones.capturas, { recursive: true });

const perfil = await mkdtemp(join(tmpdir(), 'talveg-recorrido-'));
const contexto = await chromium.launchPersistentContext(perfil, {
  channel: 'chromium',
  headless: false,
  viewport: { width: 1280, height: 860 },
  args: [
    ...(opciones.visible ? [] : ['--headless=new']),
    `--disable-extensions-except=${extension}`,
    `--load-extension=${extension}`,
  ],
});

const dormir = (ms) => new Promise((r) => setTimeout(r, ms));

// La barra vive en un Shadow DOM cerrado: se localiza por CDP y se pulsa con el
// ratón, que es lo mismo que hace una persona.
async function leerBarra(cdp) {
  const { root } = await cdp.send('DOM.getDocument', { depth: -1, pierce: true });
  let caja = null;
  const buscar = (nodo) => {
    if (nodo.attributes?.includes('barra')) caja ??= nodo;
    for (const hijo of [...(nodo.shadowRoots ?? []), ...(nodo.children ?? [])]) if (!caja) buscar(hijo);
  };
  buscar(root);
  if (!caja) return null;
  const textoDe = (n) => n.nodeType === 3 ? n.nodeValue : (n.children ?? []).map(textoDe).join(' ');
  const botones = {};
  const recoger = (n) => {
    if (n.nodeName === 'BUTTON') botones[textoDe(n).trim()] = n.nodeId;
    (n.children ?? []).forEach(recoger);
  };
  recoger(caja);
  const texto = (caja.children ?? []).filter((n) => n.nodeName !== 'DIV').map(textoDe).join(' · ').trim();
  return { texto, botones };
}

async function pulsarEnBarra(pagina, cdp, nodeId) {
  const { model } = await cdp.send('DOM.getBoxModel', { nodeId });
  const [x1, y1, , , x2, y2] = model.content;
  await pagina.mouse.click((x1 + x2) / 2, (y1 + y2) / 2);
}

async function abrirPopup(trabajadorServicio) {
  const llega = contexto.waitForEvent('page', { timeout: 10_000, predicate: (p) => p.url().includes('popup.html') });
  await trabajadorServicio.evaluate(() => chrome.action.openPopup());
  return llega;
}

async function recorrido(sw, numero) {
  await fetch(`${PORTAL}/reiniciar`, { method: 'POST', redirect: 'manual' });
  const pagina = await contexto.newPage();
  await pagina.goto(`${PORTAL}/buscar${opciones.escena ? `?escena=${opciones.escena}` : ''}`);
  await pagina.bringToFront();

  const popup = await abrirPopup(sw);
  const boton = opciones.trabajador
    ? popup.locator('*', { hasText: opciones.trabajador }).getByRole('button', { name: 'Tramitar' }).last()
    : popup.getByRole('button', { name: 'Tramitar' }).first();
  await boton.click({ timeout: 15_000 });
  if (!popup.isClosed()) await popup.close().catch(() => {});

  const cdp = await contexto.newCDPSession(pagina);
  await cdp.send('DOM.enable');
  const inicio = Date.now();
  const confirmaciones = [];
  let anterior = '';
  let foto = 0;
  while (Date.now() - inicio < TOPE_MS) {
    // Durante una navegación el árbol desaparece: se vuelve a mirar.
    const barra = await leerBarra(cdp).catch(() => null);
    if (barra && barra.texto !== anterior) {
      anterior = barra.texto;
      console.log(`  [${((Date.now() - inicio) / 1000).toFixed(1)} s] ${barra.texto}`);
      if (opciones.capturas)
        await pagina.screenshot({ path: join(opciones.capturas, `${numero}-${String(++foto).padStart(2, '0')}.png`) }).catch(() => {});
    }
    if (barra?.botones.Confirmar) {
      confirmaciones.push(barra.texto);
      await pulsarEnBarra(pagina, cdp, barra.botones.Confirmar).catch(() => {});
      await dormir(300);
    } else if (barra?.botones.Cerrar) {
      const texto = barra.texto;
      await pagina.close();
      return { segundos: (Date.now() - inicio) / 1000, confirmaciones: confirmaciones.length, fin: texto };
    }
    await dormir(80);
  }
  await pagina.close();
  return { segundos: TOPE_MS / 1000, confirmaciones: confirmaciones.length, fin: 'SIN TERMINAR' };
}

try {
  const sw = contexto.serviceWorkers()[0] ?? await contexto.waitForEvent('serviceworker', { timeout: 15_000 });
  const popup = await contexto.newPage();
  await popup.goto(`${new URL(sw.url()).origin}/popup.html`);
  const conexion = await popup.evaluate((c) => chrome.runtime.sendMessage({ accion: 'conectarManual', codigo: c }), codigo);
  await popup.close();
  if (!conexion?.ok) throw new Error(`La extensión no conecta: ${conexion?.error ?? 'sin respuesta'}`);

  const resultados = [];
  for (let i = 1; i <= Number(opciones.veces); i++) {
    console.log(`Recorrido ${i}`);
    const r = await recorrido(sw, i);
    resultados.push(r);
    console.log(`  fin: ${r.fin} · ${r.segundos.toFixed(1)} s · ${r.confirmaciones} confirmaciones`);
  }
  console.log(JSON.stringify(resultados));
} finally {
  await contexto.close();
  await rm(perfil, { recursive: true, force: true }).catch(() => {});
}
