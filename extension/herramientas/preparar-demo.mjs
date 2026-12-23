// Genera la copia de PRUEBA de la extensión para la demo local del asistente, en
// herramientas/demo-local/ (ignorada por Git). Es la única que conoce orígenes
// locales y la única con el asistente encendido; el manifiesto normal no cambia.
//
//   node extension/herramientas/preparar-demo.mjs
import { cpSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const herramientas = dirname(fileURLToPath(import.meta.url));
const extension = join(herramientas, "..");
const destino = join(herramientas, "demo-local");

// Puertos de src/CaeManager.Web/Properties/launchSettings.json y del portal ficticio.
const APLICACION = ["http://localhost:5186", "http://127.0.0.1:5186", "https://localhost:7217"];
const PORTAL = ["http://localhost:5190", "http://127.0.0.1:5190"];
const PERMISOS = ["http://localhost/*", "http://127.0.0.1/*", "https://localhost/*"];

rmSync(destino, { recursive: true, force: true });
mkdirSync(destino, { recursive: true });
for (const nombre of readdirSync(extension)) {
  if (nombre === "pruebas" || nombre === "herramientas") continue;
  cpSync(join(extension, nombre), join(destino, nombre), { recursive: true });
}

writeFileSync(join(destino, "agente-config.js"),
  `// Copia de prueba generada por preparar-demo.mjs. No se distribuye.
globalThis.TALVEG_AGENTE = Object.freeze({
  activo: true,
  origenesTalveg: ${JSON.stringify(APLICACION)},
  origenesPortal: ${JSON.stringify(PORTAL)},
});
`);

const manifiesto = JSON.parse(readFileSync(join(destino, "manifest.json"), "utf8"));
manifiesto.name += " (demo local)";
manifiesto.host_permissions.push(...PERMISOS);
manifiesto.externally_connectable.matches.push(...PERMISOS);
manifiesto.content_scripts.push({
  matches: ["http://localhost/*", "http://127.0.0.1/*"],
  include_globs: PORTAL.map((origen) => `${origen}/*`), // nunca sobre la propia aplicación
  js: ["agente-config.js", "content.js", "agente-pagina.js"],
  run_at: "document_idle",
});
writeFileSync(join(destino, "manifest.json"), JSON.stringify(manifiesto, null, 2) + "\n");

console.log(`Copia de prueba lista en ${destino}`);
console.log("En chrome://extensions: activa «Modo de desarrollador» y «Cargar descomprimida» sobre esa carpeta.");