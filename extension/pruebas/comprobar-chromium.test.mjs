import assert from 'node:assert/strict';
import { test } from 'node:test';
import { createServer } from 'node:http';
import { cp, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, extname, resolve, sep, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright';
import { idDeExtension } from '../herramientas/empaquetado.mjs';

const raiz = resolve(dirname(fileURLToPath(import.meta.url)), '../..');

test('MV3 arranca e inyecta el content script en el portal real', { timeout: 60_000 }, async () => {
  const temporal = await mkdtemp(join(tmpdir(), 'talveg-chromium-'));
  const portal = join(raiz, 'tools/PortalPruebaExtension');
  const servidor = createServer(async (peticion, respuesta) => {
    try {
      const ruta = resolve(portal, '.' + decodeURIComponent(new URL(peticion.url, 'http://localhost').pathname));
      if (!ruta.startsWith(portal + sep)) {
        respuesta.writeHead(403).end();
        return;
      }
      const contenido = await readFile(ruta);
      respuesta.writeHead(200, { 'Content-Type': extname(ruta) === '.js' ? 'text/javascript; charset=utf-8' : 'text/html; charset=utf-8' });
      respuesta.end(contenido);
    } catch {
      respuesta.writeHead(404).end();
    }
  });
  let contexto;
  try {
    await new Promise((aceptar, rechazar) => {
      servidor.once('error', rechazar);
      servidor.listen(0, '127.0.0.1', aceptar);
    });
    const origen = `http://127.0.0.1:${servidor.address().port}`;
    const extension = join(temporal, 'extension');
    await cp(join(raiz, 'extension'), extension, {
      recursive: true,
      filter: ruta => !['node_modules', 'pruebas'].includes(ruta.split(sep).at(-1)),
    });
    const manifiesto = JSON.parse(await readFile(join(extension, 'manifest.json'), 'utf8'));
    manifiesto.host_permissions.push(`${origen}/*`);
    for (const script of manifiesto.content_scripts) script.matches.push(`${origen}/*`);
    await writeFile(join(extension, 'manifest.json'), JSON.stringify(manifiesto));

    contexto = await chromium.launchPersistentContext(join(temporal, 'perfil'), {
      channel: 'chromium',
      headless: false,
      args: ['--headless=new', `--disable-extensions-except=${extension}`, `--load-extension=${extension}`],
    });
    const trabajador = contexto.serviceWorkers().find(w => w.url().endsWith('/agente-arranque.js'))
      ?? await contexto.waitForEvent('serviceworker', { timeout: 15_000 });
    // La `key` del manifiesto fija el ID: si Chromium no la respeta, el ID cambia.
    const idEsperado = idDeExtension(manifiesto.key);
    assert.equal(trabajador.url(), `chrome-extension://${idEsperado}/agente-arranque.js`);
    assert.ok(contexto.serviceWorkers().includes(trabajador));
    const origenExtension = `chrome-extension://${idEsperado}`;

    // CDP observa el mundo aislado de la extensión: el portal no puede fingir
    // desde el suyo que cargó content.js. Se comprueba un efecto en tiempo de
    // ejecución, no solo declaraciones `function` (que existen por elevación
    // aunque el guion lance en su primera sentencia): el listener de `focusin`
    // registrado al final del nivel superior de content.js tiene que haber
    // anotado el campo enfocado en `campoElegido`.
    const contentEjecutado = async (url, intentos) => {
      const pagina = await contexto.newPage();
      const cdp = await contexto.newCDPSession(pagina);
      const mundos = [];
      cdp.on('Runtime.executionContextCreated', ({ context }) => mundos.push(context));
      await cdp.send('Runtime.enable');
      await pagina.goto(url);
      await pagina.locator('#archivo').waitFor();
      try {
        for (let intento = 0; intento < intentos; intento++) {
          await pagina.focus('#archivo');
          for (const mundo of mundos.filter(m => m.origin === origenExtension || m.name === origenExtension)) {
            const resultado = await cdp.send('Runtime.evaluate', {
              contextId: mundo.id,
              expression: 'typeof hayConexion === "boolean" && campoElegido instanceof HTMLInputElement && campoElegido.id === "archivo"',
              returnByValue: true,
            });
            if (resultado.result.value === true) return true;
          }
          await pagina.evaluate(() => document.activeElement?.blur());
          await new Promise(r => setTimeout(r, 100));
        }
        return false;
      } finally {
        await pagina.close();
      }
    };

    assert.ok(await contentEjecutado(`${origen}/input-simple.html`, 100),
      'content.js debe ejecutarse en el mundo aislado de la extensión');
    // Control negativo: el mismo portal por `localhost` no está en los
    // `matches` del manifiesto. Si aquí también «se inyecta», el filtro por
    // origen del mundo aislado es vacuo y el positivo no demuestra nada.
    const origenFueraDeMatches = origen.replace('127.0.0.1', 'localhost');
    assert.equal(await contentEjecutado(`${origenFueraDeMatches}/input-simple.html`, 20), false,
      'content.js no debe ejecutarse en un origen fuera de los matches del manifiesto');
  } finally {
    try {
      await contexto?.close();
    } finally {
      await new Promise((aceptar, rechazar) => servidor.close(error => error ? rechazar(error) : aceptar()));
      await rm(temporal, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
    }
  }
});

// Los estilos y las medidas los calcula Chromium, no una simulación. El guion corre
// en la propia página, sin extensión: solo se prueba qué texto lee.
test('el asistente lee el texto que vería una persona y no el que no vería', { timeout: 60_000 }, async () => {
  const ocultos = `
    <p style="color:#fff">OCULTO-1</p>
    <p style="color:#eee">OCULTO-2</p>
    <p style="font-size:1px">OCULTO-3 con una frase larga para que ocupe</p>
    <div style="opacity:.1"><p style="opacity:.5">OCULTO-4</p></div>
    <p style="position:absolute;left:-9999px">OCULTO-5</p>
    <p style="text-indent:-9999px;overflow:hidden;white-space:nowrap">OCULTO-6</p>
    <p style="display:none">OCULTO-7</p>
    <p style="visibility:hidden">OCULTO-8</p>
    <span style="position:absolute;width:1px;height:1px;overflow:hidden;clip:rect(0,0,0,0);white-space:nowrap">OCULTO-9</span>
    <div style="height:0;overflow:hidden">OCULTO-10</div>
    <p style="transform:scale(.01)">OCULTO-11</p>
    <p style="color:oklch(1 0 0)">OCULTO-12</p>
    <div style="background:linear-gradient(#222,#242424)"><p style="color:#232323">OCULTO-13</p></div>
    <p style="-webkit-text-fill-color:transparent">OCULTO-14</p>
    <a href="/verificacion" style="color:#fff">OCULTO-15</a>
    <details><summary>VISTO-resumen</summary>OCULTO-16</details>`;
  const vistos = `
    <p>VISTO-1</p>
    <p style="color:#ccc">VISTO-2</p>
    <div style="background:#2a3441"><p style="color:#fff">VISTO-3</p></div>
    <div style="position:relative;height:60px"><div style="position:absolute;inset:0;background:#123"></div>
      <p style="position:relative;color:#fff">VISTO-4</p></div>
    <div style="height:40px;overflow:auto"><div style="height:400px"></div><p>VISTO-5</p></div>
    <div style="height:30px;overflow:hidden"><p style="position:absolute;margin-top:60px">VISTO-6</p></div>
    <p style="background:linear-gradient(red,blue);-webkit-background-clip:text;-webkit-text-fill-color:transparent">VISTO-7</p>
    <p style="font-size:9px;color:#777">VISTO-8</p>
    <p style="background:oklch(0.3 0.1 250);color:#fff">VISTO-9</p>
    <table><tr><td>VISTO-10</td><td>VISTO-11</td></tr></table>
    <a href="/icono"><svg width="16" height="16"><rect width="16" height="16"/></svg>
      <span style="position:absolute;width:1px;height:1px;overflow:hidden;clip:rect(0,0,0,0)">Rotulo-icono</span></a>
    <form method="post"><label for="c">Centro</label>
      <select id="c"><option value="">Elige</option><option value="n">VISTO-12</option></select>
      <label for="f">Documento</label><input id="f" type="file" style="opacity:0"><button>Enviar</button></form>
    <div style="height:3000px"></div><p>VISTO-13</p>`;
  const servidor = createServer((_peticion, respuesta) => {
    respuesta.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
    respuesta.end(`<!doctype html><title>Texto</title><body>${ocultos}${vistos}</body>`);
  });
  let navegador;
  try {
    await new Promise((aceptar) => servidor.listen(0, '127.0.0.1', aceptar));
    const origen = `http://127.0.0.1:${servidor.address().port}`;
    navegador = await chromium.launch({ channel: 'chromium' });
    const guion = await readFile(join(raiz, 'extension/agente-pagina.js'), 'utf8');
    const leer = async (colorScheme) => {
      const pagina = await navegador.newPage({ colorScheme });
      await pagina.goto(origen);
      if (colorScheme === 'dark') await pagina.addStyleTag({ content: ':root{color-scheme:light dark}' });
      return pagina.evaluate(async ({ guion, origen }) => {
        const oyentes = [];
        globalThis.TALVEG_AGENTE = { activo: true, origenesPortal: [origen] };
        globalThis.chrome = { runtime: { sendMessage: async () => {}, onMessage: { addListener: (f) => oyentes.push(f) } } };
        (0, eval)(guion);
        const { lectura, detalle } = await new Promise((r) => oyentes[0]({ accion: 'agenteLeer' }, null, r));
        if (!lectura) throw new Error(detalle);
        return { lectura, delNavegador: document.body.innerText };
      }, { guion, origen });
    };

    const { lectura, delNavegador } = await leer('light');
    const crudo = JSON.stringify(lectura);
    assert.match(delNavegador, /OCULTO-1\b/, 'control: el navegador sí incluye ese texto en innerText');
    assert.deepEqual(crudo.match(/OCULTO-\d+/g) ?? [], []);
    const esperados = Array.from({ length: 13 }, (_, i) => `VISTO-${i + 1}`);
    assert.deepEqual(esperados.filter((v) => !new RegExp(`${v}\\b`).test(lectura.texto)), []);
    assert.match(lectura.texto, /VISTO-resumen/);
    const etiquetas = lectura.elementos.map((e) => e.etiqueta);
    assert.deepEqual(etiquetas, ['Rotulo-icono', 'Centro', 'Documento', 'Enviar']);
    assert.match(lectura.formularios[0].texto, /Centro.*VISTO-12.*Documento.*Enviar/);

    // Con el tema oscuro del navegador el texto normal es claro: no puede darse por invisible.
    assert.match((await leer('dark')).lectura.texto, /VISTO-1\b/);
  } finally {
    await navegador?.close();
    await new Promise((aceptar) => servidor.close(aceptar));
  }
});

// Los rectángulos los calcula Chromium. Quien va a pulsar «Parar» no puede acabar en otro botón porque la barra cambie.
test('«Parar» no se mueve y ningún otro botón ocupa su sitio', { timeout: 60_000 }, async () => {
  const servidor = createServer((_peticion, respuesta) => {
    respuesta.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
    respuesta.end('<!doctype html><title>Barra</title><body><p>Portal</p></body>');
  });
  let navegador;
  try {
    await new Promise((aceptar) => servidor.listen(0, '127.0.0.1', aceptar));
    const origen = `http://127.0.0.1:${servidor.address().port}`;
    navegador = await chromium.launch({ channel: 'chromium' });
    const guiones = await Promise.all(['agente-pagina.js', 'content.js'].map((f) => readFile(join(raiz, 'extension', f), 'utf8')));
    const largo = 'Se enviarà la documentació de formació preventiva del lloc de treball. '.repeat(4);
    const progreso = { modo: 'progreso', texto: 'Paso 2 de 40' };
    const confirmar = { modo: 'confirmar', titulo: 'Asignar', detalle: 'Se pulsará «Asignar».', confirmacionId: 'c' };
    const estados = [progreso, confirmar, { ...progreso, texto: largo }, { ...confirmar, titulo: largo.slice(0, 140), detalle: largo },
      { modo: 'fin', texto: 'Terminado.' }, { modo: 'fin', texto: largo }];

    for (const [width, height] of [[1280, 860], [881, 700], [880, 700], [480, 700], [320, 640], [240, 640]]) {
      const pagina = await navegador.newPage({ viewport: { width, height } });
      await pagina.goto(origen);
      const medidas = await pagina.evaluate(async ({ guiones, estados, origen }) => {
        const raices = [];
        const original = Element.prototype.attachShadow;
        Element.prototype.attachShadow = function (o) { const r = original.call(this, o); raices.push(r); return r; };
        const oyentes = [];
        globalThis.TALVEG_AGENTE = { activo: true, origenesPortal: [origen] };
        const pendientes = [{ acreditacionId: 'a', documento: 'Formación PRL del puesto', pulsado: true }];
        globalThis.chrome = { runtime: {
          sendMessage: async (m) => (m.accion === 'obtenerEnviosPendientes' ? { ok: true, pendientes } : { ok: true }),
          onMessage: { addListener: (f) => oyentes.push(f) } } };
        for (const guion of guiones) (0, eval)(guion);
        await new Promise((r) => setTimeout(r, 50));
        return estados.map((estado) => {
          for (const oyente of oyentes) oyente({ accion: 'agenteBarra', tareaId: 't', ...estado }, null, () => {});
          return raices.filter((r) => r.host.isConnected).flatMap((r) => [...r.querySelectorAll('button')].map((b) => {
            const { x, y, width, height } = b.getBoundingClientRect();
            return { nombre: b.textContent, x, y, width, height };
          }));
        });
      }, { guiones, estados, origen });
      await pagina.close();

      const en = `${width}×${height}`;
      const { nombre: _, ...sitio } = medidas[0].find((b) => b.nombre === 'Parar');
      assert.ok(sitio.width > 0 && sitio.x >= 0 && sitio.y >= 0 && sitio.x + sitio.width <= width && sitio.y + sitio.height <= height, `${en}: «Parar» a la vista`);
      const nombres = medidas.map((botones) => botones.map((b) => b.nombre));
      assert.ok(nombres[1].includes('Confirmar') && nombres[4].includes('Cerrar') && nombres.every((n) => n.includes('Lo he enviado')),
        `${en}: control, se miden todos los botones`);
      medidas.forEach((botones, i) => {
        for (const { nombre, ...r } of botones) {
          if (nombre === 'Parar') assert.deepEqual(r, sitio, `${en}, estado ${i}: «Parar» se ha movido`);
          else assert.ok(r.x >= sitio.x + sitio.width || r.x + r.width <= sitio.x || r.y >= sitio.y + sitio.height || r.y + r.height <= sitio.y,
            `${en}, estado ${i}: «${nombre}» pisa el sitio de «Parar»`);
        }
      });
    }
  } finally {
    await navegador?.close();
    await new Promise((aceptar) => servidor.close(aceptar));
  }
});
