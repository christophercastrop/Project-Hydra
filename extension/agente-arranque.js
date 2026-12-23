// Punto de entrada del service worker. El orden importa: el indicador y el bucle
// del asistente tienen que existir antes de que background.js los use.
import "./agente-config.js";
import "./agente-bucle.js";
import "./background.js";
