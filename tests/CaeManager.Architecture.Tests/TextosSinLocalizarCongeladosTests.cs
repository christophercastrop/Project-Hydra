using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Trinquete de la migración de textos de interfaz a recursos <c>.resx</c>
/// (localización es-ES/ca-ES). Cuenta, por superficie de <c>CaeManager.Web</c>
/// —cada carpeta de <c>Features/</c>, cada carpeta de <c>Components/</c> y cada
/// carpeta suelta de Web—, las cadenas <b>distintas</b> de texto natural que
/// siguen escritas a mano en <c>.razor</c> y <c>.cs</c> en vez de salir de un
/// <c>IStringLocalizer</c>.
///
/// <para>
/// <b>Igualdad, no techo</b>: el recuento de cada superficie tiene que coincidir
/// con <see cref="Congelado"/>. Si sube, se ha escrito texto nuevo sin
/// localizar; si baja, se ha migrado texto y la cifra se baja en el mismo
/// commit, para que el trinquete apriete y lo migrado no pueda volver. Una
/// superficie que no aparece en el diccionario tiene techo 0: una Feature nueva
/// nace localizada.
/// </para>
///
/// <para>
/// <b>Qué ve y qué no</b> (heurística léxica, no semántica; medida sobre el
/// árbol en el inventario del incremento): atributos de texto conocidos del
/// DesignSystem y de HTML (<c>Etiqueta="…"</c>, <c>aria-label="…"</c>…), texto
/// entre etiquetas de markup, y literales C# que parecen lenguaje natural
/// (tilde, «¿¡», palabra vacía seguida de palabra, o dos palabras con la
/// primera en mayúscula) más las etiquetas de una palabra en brazos de
/// <c>switch</c>, ternarios y <c>return</c>. Excluye a propósito las
/// sentencias con <c>throw new …Exception</c>, <c>Log*</c>, <c>logger.</c>,
/// <c>Console.</c> y <c>Regex</c>: no son interfaz. No ve una palabra suelta
/// en minúscula, ni textos que llegan de datos (catálogos sembrados, mensajes
/// de <c>Result</c> de Application, excepciones de Domain): esos tienen su
/// propio incremento. Tras migrar, el español no puede quedarse como valor por
/// defecto dentro de la llamada (<c>T["Clave", "Guardar"]</c>): seguiría
/// contando, y es lo correcto.
/// </para>
/// </summary>
public class TextosSinLocalizarCongeladosTests
{
    /// <summary>
    /// Cadenas distintas sin localizar por superficie. Solo baja: cada PR de
    /// migración de una Feature pone aquí su cifra nueva (0 si la termina).
    /// </summary>
    private static readonly Dictionary<string, int> Congelado = new(StringComparer.Ordinal)
    {
        ["ApiKeys"] = 46, // 45 → 46 el 2026-11-09 SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle (páginas InteractiveServer sin prerender); baja cuando el título se localice.
        ["Auditoria"] = 70, // 72 → 70 el 2026-12-04: las cabeceras del Excel de Auditoría pasan a TextosAuditoria (es-ES y ca-ES). Antes, 70 → 72 el 2026-11-09 SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle (páginas InteractiveServer sin prerender); baja cuando el título se localice.
        ["AuditoriaIa"] = 51, // 50 → 51 el 2026-11-09 SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle (páginas InteractiveServer sin prerender); baja cuando el título se localice.
        ["Bandeja"] = 104, // 103 → 104 el 2026-11-09 SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle (páginas InteractiveServer sin prerender); baja cuando el título se localice. Antes: 104 → 103 el 2026-10-22: los rótulos de recuento de GrupoCola pasan a TextosMiTrabajo. 105 → 104 el 2026-10-09 (lote 1 de defectos de recorrido del piloto, L1): la tabla del lote de reclamación deja de llevar la cabecera «Trabajador»; el nombre va bajo el tipo de documento, sin texto fijo. Antes: 106 → 105 el 2026-10-04 (CampoSelectAvanzado): el selector de orden deja de llevar «Impacto» y «Fecha límite» como marcado; ahora son datos de la lista de opciones, que el detector no cuenta (SIN migrar a .resx). Antes: 108 → 106 el 2026-10-03 (bloqueo por Centro): desaparecen «Alta pendiente» y «Adjuntar» de TipoItemBandejaUi. Antes: 107 → 108 el 2026-10-02 (resto D-07/D-27) SIN migrar: «Clientes empresariales» (SelectorLoteDocumental) pasa a mayúscula inicial como manda CONTRATO_TERMINOLOGIA § 3.2 y la heurística lo empieza a ver.
        ["Blindaje42"] = 44, // 46 → 44 el 2026-12-26: el rótulo del justificante del historial y su error de lectura pasan a TextosBlindaje42 (es/ca-ES).
        ["BusquedaGlobal"] = 69, // 68 → 69 el 2026-10-18 (Cuadro de dirección) SIN migrar: la entrada «Ir a Cuadro de dirección» de la paleta es un literal de CoberturaDePaleta.cs, como las demás «Ir a …». Antes: 69 → 68 el 2026-10-18 (paleta 1:1 con la maqueta): la tecla «Esc» de la leyenda pasa a «esc», como la maqueta, y el detector la cuenta una sola vez con el «esc» del chip de cierre (los textos iguales de una superficie se deduplican). 70 → 69 el 2026-10-18 (paleta por DNI/NIE/CIF): el placeholder del buscador y los textos nuevos de la búsqueda por documento van a TextosBusquedaGlobal.resx; el placeholder anterior, escrito a mano, desaparece.
        // 312 → 313 el 2026-09-25 (P1-X2): la rama «No requiere gestión CAE» de
        // EstadoCentroUi.Texto. Es un switch estático sin localizar entero; migrar
        // solo la rama nueva lo dejaría a medias. Los demás textos de P1-X2 van a
        // TextosCentros.resx. Baja cuando se migre EstadoCentroUi completo.
        ["Centros"] = 223, // 239 → 223 al localizar vacío y baja en lote. Antes: 240 → 239 al localizar el aviso de reclamación enviada en Centro 360. Antes, 241 → 240 al localizar la etiqueta de la matriz de asignación. Antes, 254 → 241 el 2026-11-09 (modal «Requisitos del Centro» rediseñado): el drawer «Configurar requisito» y sus literales se retiran y los textos de la fila, el panel de ajustes, el buscador y los estados vacío y sin coincidencias van a TextosCentros.resx (con su .ca-ES.resx). 255 → 254 el 2026-11-07 (bloque Empresa «Por vencer»): el aria de la tabla del bloque Empresa sale a TextosCentros.resx. 256 → 255 el 2026-10-28 (drawer «Asignar trabajador» al kit DrawerFormulario): el pie artesanal sale del markup; recuento medido sin migrar textos. 258 → 256 el 2026-10-21 (recuentos documentales): «por vencer» y «sin confirmar o sin validar» de los totales del acordeón van a TextosCentros.resx. 261 → 258 el 2026-10-21 (Configurar requisito): el título del drawer, la ayuda de «Incluido», la etiqueta y la ayuda del archivo del Centro y el aviso de guardado van a TextosCentros.resx. 278 a 261 el 2026-10-20 (Centro 360 del paquete 20-10): las nuevas pestañas y la tabla de plataforma usan TextosCentros. Antes: 279 → 278 el 2026-10-20 (FichaNoEncontrada): la ficha del Centro ausente pasa al componente común y el error real deja de decir «Puede que ya no exista o que no tengas acceso». Antes: 282 → 279 el 2026-10-18 (lista 1:1 con la maqueta): se retiran los literales de los grupos contraíbles, del resumen por grupo y de «Ver el centro completo». Antes: 285 → 282 el 2026-10-17 (pasada visual de staging): el bloque Empresa de Centro 360 pasa a fila de ListaRelaciones; se retiran los literales de la ventana de contexto del contador («Documentación de la empresa» y su recuento accesible) y los textos nuevos de la fila (nota, estado, nombres accesibles y title de la cifra) van a TextosCentros.resx con su .ca-ES.resx. Antes: 293 → 292 el 2026-10-12 (entrega B, fila desplegada): se retira el literal «Asignaciones con incidencias» de Centros.razor (ModoListado oculta la barra y el buscador del acordeón); sin migrar. 294 → 293 el 2026-10-12 (pie común): se retira la etiqueta nominal del paginador; el contador se localiza en TextosComunes. Antes:  296 → 294 el 2026-10-12 (tarjeta compartida), SIN migrar: TextoRazor tomaba el > de => por fin de etiqueta y contaba como markup dos líneas C#: «g.Centros[0].Id);» y «var clavesDeGrupo = new ClavesDeHermanos();». El bloque @{ ... } introduce la llave que la regex excluye y elimina esos dos falsos positivos. Rehecha A: medidos 293 (84 atributos, 100 markup, 109 C#), sin delta respecto a su base.  297 → 296 el 2026-10-11 (P6, etiquetas): el nombre accesible de las ventanas de Centro 360 usa los mismos rótulos del listado. 298 → 297 el 2026-10-11 (P6): los recuentos de Centro 360 reutilizan los rótulos localizados del listado por causa. 299 → 298 el 2026-10-09 (rótulo «Cliente») SIN migrar: «Cliente empresarial» pasa a «Cliente» y un literal de una sola palabra es invisible a la heurística; el texto sigue sin localizar. 302 → 299 el 2026-10-09 (listados 2/7): la pastilla y el chip de estado dan paso a FranjaEstado y EstadoFila, y los rótulos de estado salen de TextosVigenciaDocumento.resx. Antes: 303 → 302 el 2026-10-09 (FS-15): el aviso «No hay ningún buzón…» sin salida se retira y lo sustituye AvisoSinBuzonCorreo, que sale de TextosComunes.resx (con su ca-ES). Antes: 307 → 303 el 2026-10-05 (rediseño de listados, fase 1): la cabecera, la barra de filtros y el estado vacío por filtros de /centros pasan a TextosCentros.resx. Antes: 310 → 307 el 2026-10-03 (bloqueo por Centro): la tolerancia y la vigencia propia del requisito van a TextosCentros.resx y se retiran literales de «Sin vencimiento en este centro». Antes: 311 → 310 el 2026-10-03 (S4): la celda de vigencia del acordeón deja de llevar el literal «Sin caducidad» y usa EstadoDocumentoUi.TextoSinFechaDeVencimiento (de Documentos). 310 → 311 el 2026-10-02 (resto D-07/D-27) SIN migrar: la cabecera «Cliente» de CentrosEndpoints (Excel de exportación) pasa a «Cliente empresarial», texto que ya contaba como rótulo de Centros.razor; el detector suma por categoría (literal C# y markup), no por texto distinto. 309 → 310 (D-17): «Sin datos» de EstadoCentroUi.Texto, static switch sin localizar entero (precedente P1-X2). 313 → 310 el 2026-09-29: lote 3, textos nuevos y varios de la cabecera/menú de fila a TextosCentros.resx. 310 → 309: «Más» y «Exportar asignaciones».
        // 256 → 250 el 2026-09-28 (piloto del patrón de lista) SIN migrar a .resx: la pantalla dejó de
        // pintar rótulos con el nombre del filtro dentro de la opción («Estado: todos», «Gestor CAE: todos»),
        // los textos de «Limpiar todo» / «Guardar filtro» / «Filtros guardados…» pasaron a BarraFiltros
        // (que los localiza en TextosComunes) y desaparecieron «Vista rápida», «Operar →» y «Ejecutivo».
        // Entran «Todos», «Criticidad», «Más», «Ver ficha 360» y «Búsqueda: \"». Recuento por diferencia
        // con un port del detector (no ejecutado en .NET): la CI confirma la cifra o la corrige.
        ["Clientes"] = 193, // 194 → 193 el 2026-12-26 SIN migrar a .resx: FormularioRapidoCliente pasa el error con @ y deja de contar como texto. Antes: 192 → 194 el 2026-11-09 SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle (páginas InteractiveServer sin prerender); baja cuando el título se localice. Antes: 194 → 192 el 2026-10-22 (Cliente 360, segunda parte): etiqueta del CIF y aviso de nota interna a TextosClientes (es/ca-ES). Antes:  195 → 194 el 2026-10-20 (FichaNoEncontrada): Lectura IA del Cliente ausente pasa al componente común y su error real deja de decir «puede que no tengas acceso». Antes: 203 → 195 el 2026-10-18 (lista de Clientes 1:1 con la maqueta: sin QuickGrid, sin la celda «Gestor CAE» ni el formulario de edición de la lista); antes, 204 → 203 el 2026-10-12 (pie común): se retira la etiqueta nominal del paginador; el contador se localiza en TextosComunes. Antes:  205 → 204 el 2026-10-09 (cierre de listados, línea L) SIN migrar a .resx: desaparece la cabecera literal «CIF» al pasar el CIF a la segunda línea de la identidad. 226 → 205 el 2026-10-09 (listados, adopción D): la fila pierde el menú «⋯» y el drawer de vista previa (ClientePreviewDrawer, eliminado) deja paso al panel; los rótulos nuevos de la fila salen de TextosClientes.resx. Antes: 231 → 226 el 2026-10-09 (listados 2/7): la pastilla y el chip de estado dan paso a FranjaEstado y EstadoFila, y los rótulos de estado salen de TextosVigenciaDocumento.resx. Antes: 248 → 231 el 2026-10-05 (rediseño de listados, fase 1, piloto en Clientes empresariales): la cabecera, las pastillas, el buscador y el menú «⋯» se migraron a TextosClientes/TextosComunes (es + ca-ES); «Gestor CAE» y «Alta guiada» siguen literales porque su valor ca-ES sería idéntico (ParidadDeValoresCaEsCongelada). 249 → 248 el 2026-10-02 (resto D-07/D-27) SIN migrar: formas antiguas («Cliente creado correctamente.», «Cliente crítico», «Editar cliente»…) se funden con las nuevas con «Cliente empresarial». 250→249 (D-29): «Ver ficha 360» pasó a «Abrir ficha 360», que ya contaba en esta superficie (ClientePreviewDrawer). No se ha migrado nada a .resx.
        ["Comercial"] = 62, // 61 → 62 el 2026-11-09 SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle (páginas InteractiveServer sin prerender); baja cuando el título se localice.
        ["Components/Account"] = 84, // 85 → 84 el 2026-12-26: la nota de acceso con correo y contraseña pasa a TextosCuenta (es/ca-ES). Antes: 86 → 85 el 2026-10-31 (botón de Microsoft): «continuar con Microsoft» pasa a TextosCuenta (es/ca-ES). Antes: 90 → 86 el 2026-10-25 (D-3, invitación previa): los dos errores del SSO pasan a TextosCuenta (es/ca-ES) y se retira el correo de «usuario pendiente» al no haber alta automática. Antes: I-11a: se retira el error que distinguía la recuperación y su asunto pasa al servicio de recuperación.
        ["Components/DesignSystem"] = 42, // 45 → 42 al localizar el filtro y los dos vacíos de SelectorMultiple en TextosComunes (es y ca-ES). 46 → 45 el 2026-12-24: «Buscar…» de SelectorMultiple pasa a TextosComunes.SelectorBuscarMarcador. Antes: 47 → 46 el 2026-10-16: «Selección múltiple» de BarraHerramientasLista pasa a TextosComunes.SeleccionMultiple. Antes: 48 → 47 el 2026-10-09 (FS-15): el aviso «No hay ningún buzón…» sin salida se retira y lo sustituye AvisoSinBuzonCorreo, que sale de TextosComunes.resx (con su ca-ES). Antes: 50 → 48 el 2026-10-05 (rediseño de listados, fase 1): «Expandir todos» y «Contraer todos» de BarraHerramientasLista pasan a TextosComunes (ExpandirTodo, ContraerTodo). Antes: 51 → 50 el 2026-10-03 (S12, lote 3a): «Cargando…» (aria-label de EstadoCargando y title de «Guardar» de DrawerFormulario) pasa a TextosComunes.Cargando, con su ca-ES. 51 → 49 el 2026-10-03 (S12, lote 2a) SIN migrar: «Cancelar» y «Enviar» de RedactarMensajeDrawer pasaron a TextoCancelar/TextoGuardar de DrawerFormulario, atributos que el detector no veía. 49 → 51 el mismo día (S12, lote 2b): el detector ya ve esos atributos del kit (AtributoDeKit), así que vuelve la cifra real; la deuda no es nueva, es la que el punto ciego ocultaba.
        // 92 → 77 el 2026-09-23 SIN migrar nada: los rótulos del menú lateral pasaron del marcado
        // de NavMenu.razor a literales de CatalogoMenuLateral.cs, y la heurística no ve un literal
        // de una sola palabra («Dashboard», «Empresas»…). Siguen sin localizar; su migración a
        // .resx es un incremento pendiente, no algo que esta cifra certifique.
        // 76 → 77 el 2026-10-02 (D-07/D-27) SIN migrar: el rótulo del menú «Clientes» pasó a «Clientes empresariales» (CONTRATO_TERMINOLOGIA § 3.2); una palabra era invisible a la heurística, dos no. El 2026-10-09 vuelve a «Clientes» (decisión de rótulo) y la cifra baja por lo mismo, al revés.
        ["Components/Layout"] = 67, // 66 → 67 el 2026-11-18 (AF-01): el título «Control de acceso» del grupo de menú es el literal de reserva del registro; su texto localizado vive en TextosComunes (MenuGrupoControlAcceso), como el de «Mis Clientes» (MenuGrupoInboundTec). // 65 → 66 el 2026-10-18 (Cuadro de dirección) SIN migrar: la entrada «Indicadores de IA y BPO» del catálogo del menú es un rótulo literal, como los demás enlaces del catálogo (medido). Antes: 67 → 65 el 2026-10-18 (navegación 1:1 con Design): «Auditoría» y «Administración de plataforma» del catálogo del menú salen a TextosComunes (MenuAuditoria, MenuAdministracionPlataforma, con su ca-ES) y la marca TAL/EG pasa a constantes de C# de MainLayout (es un nombre propio: no se traduce). Antes: 68 → 67 el 2026-10-09 (rótulo «Cliente») SIN migrar: «Cliente empresarial» pasa a «Cliente» y un literal de una sola palabra es invisible a la heurística; el texto sigue sin localizar. 74 → 68 el 2026-10-04 (rediseño -7, barra lateral +1 «Mi equipo» sin migrar; rediseño de la cabecera): «Cerrar sesión», «Mi firma: abre tu firma y tus datos de usuario» y los rótulos de VistasTecnicas dejan de ser literales de MainLayout/SelectorVistaDemo y salen de TextosComunes.resx (con su ca-ES).
        ["Components/Legal"] = 174, // 163 → 174 el 2026-11-03 SIN migrar a .resx: el apartado 3 de PoliticaPrivacidad nombra a Anthropic como subencargado de IA (copia literal de LISTA_SUBENCARGADOS de Negocio). Las páginas legales son una copia en español del documento aprobado y no tienen .ca-ES.resx: traducir al catalán un fragmento suelto, sin revisión legal, dejaría el documento a medias. Baja cuando se localicen las páginas legales completas.
        ["Components/Pages"] = 15, // 18 → 15 el 2026-10-21 (404 con volver a la lista y estado del sistema): «Código para soporte», la ayuda, el texto de copia y los rótulos «Volver a la lista de…» salen de TextosComunes.resx con su .ca-ES.resx.
        ["Components/Workspace"] = 57,
        ["Comunicaciones"] = 247, // 264 → 247 al localizar redacción de mensajes y archivos adjuntos. Antes: 265 → 264 el 2026-12-24: el rótulo de la fecha de caducidad al subir un adjunto como documento pasa a TextosVigenciaDocumento (es-ES y ca-ES). Antes, 271 → 265 el 2026-12-24: la descripción y el vacío de «Mi buzón personal» pasan a TextosListaConversaciones.resx y «Tipo de documento» de la revisión de sugerencias a TextosSugerenciasIa.resx (con sus ca-ES). Antes: 272 → 271 el 2026-11-21 (PR-C3, rótulos del cajón de «Redactar correo»): los rótulos del cajón («Desde», «Para», «Asunto», «Mensaje») pasan a TextosListaConversaciones.resx (con su ca-ES); «Nuevo correo» ya salía de .resx y se renombra a «Redactar correo». Antes: 273 → 272 el 2026-11-20 (PR-C1, selector «Vista» y chips de canal de la bandeja): los rótulos del conmutador pasan a TextosListaConversaciones.resx (con su ca-ES). Antes: 278 → 273 el 2026-11-10 al migrar a .resx la cabecera, los estados y la nota interna de la bandeja (maqueta 2026-11-01); 276 → 278 el 2026-11-09 SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle (páginas InteractiveServer sin prerender); baja cuando el título se localice. Antes: 277 a 276 (S-C-2): los avisos de la carga de adjuntos de correo pasan a TextosErroresConversaciones.resx (con su ca-ES) y se retira el literal de Bandeja. // 280 a 277: selector de macros localizado en es-ES y ca-ES. // 294 → 280: núcleo del 20-10, textos retirados y cabecera de tabla localizada. // 300 → 298 el 2026-10-09 (rótulo «Cliente») SIN migrar: «Cliente empresarial» pasa a «Cliente» y un literal de una sola palabra es invisible a la heurística; el texto sigue sin localizar. 302 → 300 el 2026-10-09 (FS-15): el aviso «No hay ningún buzón…» sin salida se retira y lo sustituye AvisoSinBuzonCorreo, que sale de TextosComunes.resx (con su ca-ES); eran dos literales (el toast de «Redactar» y la alerta de «Pedir prioridad»). Antes: 312 → 302 el 2026-10-04 (errores accionables de la pantalla de conversaciones a TextosErroresConversaciones.resx, 10 literales migrados). Antes: 310 → 312 el 2026-10-02 (resto D-07/D-27) SIN migrar: «este Cliente empresarial» (Macros) y «mismo Cliente empresarial» (AccionCenter) pasan a llevar mayúscula en medio de la frase y el detector los empieza a ver; se funden además las formas «Cliente» y «Cliente (opcional)».
        // Migrada a TextosConfiguracion: el 1 restante es un falso positivo del
        // detector, la cabecera «@for (var indice = 0; indice < Grupos.Count; …)»
        // de Configuracion.razor, que el '<' de la comparación hace pasar por texto.
        ["Configuracion"] = 1,
        // 57 → 55 el 2026-09-24 al migrar el estado vacío «Sin cartera asignada» de Inicio a
        // TextosInicio.resx (aterrizaje en Mi trabajo, D-2). El resto de Inicio sigue sin migrar.
        // 50 → 49 al localizar la pista de la próxima visita y 49 → 47 al llevar el título y la descripción
        // del contexto sin datos a TextosInicio.resx y su versión en catalán.
        ["Dashboard"] = 39, // 46 → 39 al localizar anillo de cumplimiento e indicadores. Antes: 52 → 50 el 2026-12-24: el título y la descripción del error de carga de Inicio salen de TextosInicio.resx. Antes: 53 → 52 al mover la instancia de claves en Inicio: el detector tomaba por texto «(var i = 0; i» del @for de los grupos (falso positivo; no se ha localizado texto). Antes: 55 → 53 el 2026-10-21 (revisión 1:1 del piloto): el detalle del anillo y las pistas de «Centros / plataformas» y «Vigentes» salen de TextosInicio.resx.
        // 89 → 1 el 2026-09-23 al migrar la Feature a TextosDashboardEjecutivo.resx. El 1 que
        // queda NO es texto: es un falso positivo del detector de markup, que toma por texto lo
        // que hay entre el «>» de <CampoSelect …> y el «<» del genérico de
        // «@foreach (var preset in Enum.GetValues<PresetPeriodoKpi>())». No se reescribe el
        // bucle para esquivar la heurística; si el detector aprende a ignorar código Razor,
        // esta entrada se retira.
        ["DashboardEjecutivo"] = 1,
        ["Delegaciones"] = 82, // 86 → 82 el 2026-12-24: el acceso de Soporte TALVEG deja de ofrecer la elección de permiso y se van sus cuatro textos. Antes: 87 → 86 al localizar el aviso de gestión desde la organización de origen.

        // 320 → 321 el 2026-11-13 SIN migrar a .resx: la cabecera «Plataformas CAE» del Excel del listado (D-20) es rótulo de columna del archivo, como las demás de DocumentosEndpoints.
        ["Documentos"] = 244, // 258 → 244 al localizar alta e historial de reclamaciones. Antes: 259 → 258 el 2026-12-26: el error de guardado sin respuesta de DrawerGestionDocumento sale de su .resx. Antes: 315 → 270 el 2026-11-13 (PR7, Revisión IA en el lateral): RevisionIaTab pasa a la pantalla propia con la revisión en un lateral y todos sus textos (selector, filtros, «n de m», motivo, lista de campos, avance, rótulo de «Confirmar todos») salen a TextosDocumentos.resx (RevIa*, con su .ca-ES.resx); recuento medido. Antes: 321 → 315 el 2026-11-13 (PR5 del lienzo de Documentos): «Patrones de falta» sale de la pestaña Preventivo y pasa, ya localizada en TextosAlertas, a la sección «Faltan documentos» de /alertas; recuento medido. 321→ 320 el 2026-11-12 (esta rama: DrawerGestionDocumento deja de pintar el literal «Archivo adjuntado correctamente.», que ahora pinta ZonaSoltarArchivo con TextosComunes). 324 → 321 el 2026-11-11: los rótulos de la barra de pestañas (Estado, Plataformas CAE, Reclamaciones, Preventivo, Revisión IA, Plantillas y su etiqueta de grupo) salen a TextosDocumentos.resx (con su .ca-ES.resx) en el componente compartido BarraPestanasDocumentos; recuento medido. Antes: 323 → 324 el 2026-11-09 SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle (páginas InteractiveServer sin prerender); baja cuando el título se localice. Antes: 338 → 323 el 2026-11-06 (Revisión IA 1:1 con la maqueta): los textos nuevos del detalle, de la tabla de comparación y de la cabecera van a TextosDocumentos.resx (RevIa*, con su .ca-ES.resx) y el rediseño del detalle retira literales propios de la tarjeta; recuento medido. 340 → 338 el 2026-10-23: el título del listado y «Sin adjunto» pasan a recursos es/ca-ES; 343 → 340 el 2026-10-21 (Flujos 04: título, vacío y error del historial de Reclamaciones a .resx); 344 → 343 el 2026-10-21 (Flujos 03): el título de error de PlataformaTab sale a TextosDocumentos.resx (PlatErrorCargaTitulo); 355→ 344 el 2026-10-19 (lista 1:1 con Design): cabeceras, agrupación, estados vacíos y gestión pasan a recursos es/ca-ES; el selector nuevo nace localizado. Antes: 421 → 355 el 2026-10-18 (maqueta de Subida múltiple): los textos de SubidaMasiva.razor y SubidaMasiva.razor.cs salen a TextosSubidaMasiva.resx (125 claves, con su .ca-ES.resx). 422 → 421 el 2026-10-12 (visor de PDF en modal): «Ver PDF» y su nombre accesible salen a TextosDocumentos.resx. 423 → 422 el 2026-10-12 (pie común): se retira la etiqueta nominal del paginador; el contador se localiza en TextosComunes. Antes:  430 → 423 el 2026-10-09 (listados adopción F): la fila pierde el menú «⋯» y el diálogo de la baja individual. Antes: 433 → 430 el 2026-10-09 (listados 2/7): la pastilla y el chip de estado dan paso a FranjaEstado y EstadoFila, y los rótulos de estado salen de TextosVigenciaDocumento.resx. Antes: 445 → 433: cabecera y filtros fase 1 se localizan; se retiran rótulos repetidos. // 446 → 445 el 2026-10-04 (CampoSelectAvanzado): el selector de sello de FirmaEnCampoTab deja de llevar «Ninguno» como <option> y pasa a la lista de opciones (SIN migrar a .resx). Antes: 454 → 446 el 2026-10-04: la aceptación en bloque de RevisionIaTab sustituye el lote del 95 %, y sus textos nuevos van a TextosDocumentos.resx. 455 → 454 el 2026-10-02: «Enviadas» y «+ Nueva reclamación» pasan de marcado a la lista de pestañas de ReclamacionesTab (D-30; sigue sin localizar, solo cambia de lugar). 459 → 458 el 2026-09-26: borrado en lote de Documentos.razor a TextosDocumentos.resx (FS-09). 458 → 455 el 2026-09-29: lote 3, chips, «Más» y textos del 4a a TextosDocumentos.resx.
        ["Empresas"] = 173, // 174 → 173 el 2026-12-26 SIN migrar a .resx: FormularioRapidoEmpresa pasa el error con @ y deja de contar como texto. Antes: 173 → 174 el 2026-11-09 SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle (páginas InteractiveServer sin prerender); baja cuando el título se localice. Antes: 174 → 173 el 2026-10-20 (FichaNoEncontrada): Detección de trabajadores con la Empresa ausente pasa al componente común y su error real deja de decir «puede que no tengas acceso». Antes: 177 → 176 el 2026-10-17 (revisión de Design §C, Gestor CAE solo lectura): CabeceraGestorCae calcula su vista en @code y el marcado ya no deja C# suelto entre dos etiquetas, que el medidor leía como un texto. Antes: 178 → 177 el 2026-10-12 (pie común): se retira la etiqueta nominal del paginador; el contador se localiza en TextosComunes. Antes:  179 → 178 el 2026-10-10 (cierre de listados I): las cabeceras de columna «Detecciones» y «Cumplimiento» de Empresas.razor pasan a TextosEmpresas.resx (ColDetecciones, ColCumplimiento) con su ca-ES; la heurística las medía como un solo texto. 182 → 179 el 2026-10-09 (rótulo «Cliente») SIN migrar: «Cliente empresarial» pasa a «Cliente» y un literal de una sola palabra es invisible a la heurística; el texto sigue sin localizar. 183 → 182 el 2026-10-09 (listados 2/7): la pastilla y el chip de estado dan paso a FranjaEstado y EstadoFila, y los rótulos de estado salen de TextosVigenciaDocumento.resx. Antes: 193 → 183 el 2026-10-09, dos retiradas: el rótulo con recuento de la fila desplegada (dos formas) desaparece, y su vacío y su error pasan a reutilizar VacioClientesDescripcion y ErrorClientes de TextosEmpresas.resx. Y la fila sin menú «⋯»: se van el menú de la fila y el diálogo de la baja individual, que ahora solo vive en la selección múltiple. Antes: 194 → 193 el 2026-10-05 (columnas de la maqueta): la cabecera «Razón social» + «CIF» pasa a una sola columna «Empresa» de TextosEmpresas.resx. Antes: 198 → 194 el 2026-10-05 (rediseño de listados, fase 1): exportar, buscador y pastilla de /empresas pasan a TextosEmpresas.resx. 176 → 174 el 2026-10-18 (lista de Empresas 1:1 con la maqueta del export de Design, #1419): desaparecen el conteo «N de M … con estos filtros» (el pie ya lo localiza) y el detalle del estado de filtro vacío, que la maqueta no lleva.
        ["Extension"] = 29, // 29 → 30 el 2026-11-09 SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle (páginas InteractiveServer sin prerender); baja cuando el título se localice. 30 → 29 el 2026-11-16: la vigencia del token en /cuenta/extension pasa a ExtensionVigenciaToken (#1891).
        ["Facturacion"] = 96,
        ["GestionRoles"] = 51, // 50 → 51 el 2026-11-19 (AF-01) SIN migrar: la descripción del rol «Control de acceso» es un literal más del diccionario de descripciones, como las de los demás roles.
        // 166 → 15 el 2026-09-23 al migrar la Feature a TextosImportacion.resx. 15 → 18 el 2026-09-25 al
        // enseñar las columnas de la plantilla de Documentos. Ninguno de los 18 es interfaz pendiente:
        // - 12 son CONTRATO del archivo, no interfaz: rótulos de columna que escribe GenerarPlantilla
        //   y lee el parser («Razón social», «Crítico (C/N)», «Dirección», «Código», «Contrato
        //   vigente hasta», «Fecha de nacimiento», «Crítico») y la fila de ejemplo de la plantilla
        //   de Clientes («Calle Ejemplo 1, Ciudad», «Nombre Apellidos — email@ejemplo.com»); y los de la plantilla
        //   de Documentos («Tipo de documento», «Fecha de emisión» y el ejemplo «Certificado de aptitud
        //   médica»).
        //   Localizarlos rompería la importación en ca-ES; los Web.Tests los comparan con la
        //   plantilla generada.
        // - 1 se persiste: «Excepción no controlada durante la importación.» va a
        //   HistorialImportacion.MensajeError; es dato, no se localiza.
        // - 5 son falsos positivos del detector de markup: código Razor entre «>» y «<»
        //   («(var i = 0; i», «(numero», «.ToString("dd/MM/yy HH:mm")») y los corchetes anidados de
        //   @Textos[ClavesPasos[i]] y @Textos["BotonContinuarConPlantilla", Textos[…].Value].
        ["Importacion"] = 18,
        // Superficie nueva (2026-11-15): las pantallas «Documentos por validar» y «Validación» de Inbound nacen SIN migrar a
        // .resx, con el texto de la maqueta en el marcado. Baja cuando se localicen (es y ca-ES).
        // 201 → 554 (461 de la tanda 2 más 93 de las tarjetas 14 y 15) el 2026-11-16 SIN migrar a .resx: «No aplica», «Reglas de aviso» y «Gobierno de Inbound» (tanda 2) nacen con el texto de
        // la maqueta en el marcado, como las dos de Validación. Baja cuando se localicen.
        // 554 → 552 el 2026-11-17: la demo mínima de Validación (cola real, Validar y Rechazar) nace con sus textos en
        // TextosValidacionInbound.resx y migra los del documento sin páginas.
        // 552 → 550 el 2026-11-18 (D-12): el aviso «Lo subiste tú» del marcado y su literal en C# pasan a
        // TextosValidacionInbound.resx (SubidoPorTi y SubidoPorTiQuienValida, con su .ca-ES.resx); recuento medido.
        // 550 → 497 el 2026-12-10 (B-16): «No aplica» pasa a la fila del requisito con sus textos en TextosNoAplica.resx (con su
        // .ca-ES.resx); se retiran DialogoNoAplica y los literales del panel antiguo. Recuento medido.
        // 497 → 470 el 2026-12-10 (B-29, PR 3): «Información del Centro» deja de ser vista previa y sus textos (pantalla y
        // adaptador) se localizan en TextosInformacionDelCentro.resx, con su .ca-ES.resx, en lugar de nacer en el marcado.
        // 470 → 469 el 2026-12-12 (#578, 9a9c22051): al mostrar los requisitos base, la ficha del Centro retira la
        // descripción del estado vacío que anunciaba que todavía no se podían consultar. No se migró a .resx.
        // 469 → 371 el 2026-12-13: los textos de ValidacionDocumento pasan a TextosValidacionInbound.resx y su .ca-ES.resx.
        // Se conservan en castellano los valores que el servicio recibe para los motivos de rechazo y las faltas.
        // 371 → 328 el 2026-12-13: DocumentosPorValidar, BarraLoteValidacion y PastillaFiltroBuscable pasan a
        // TextosValidacionInbound.resx y su .ca-ES.resx. Se mantienen los valores de los filtros y las claves de agrupación.
        // 328 → 263 el 2026-12-13: «Mis centros» y la ficha del Centro pasan a TextosCentroInbound.resx
        // y su .ca-ES.resx. Recuento medido en toda la superficie Inbound.
        // 263 → 229 el 2026-12-13: la lógica de validación, el aviso de «Deshacer» y los textos en C# de las dos pantallas
        // pasan a TextosValidacionInbound.resx y su .ca-ES.resx. Recuento medido en toda la superficie Inbound.
        // 229 → 227 el 2026-12-13: el aviso de ajustes no disponibles de Gobierno pasa a TextosCadenasInbound.resx.
        // 227 → 72: Reglas de aviso pasa a TextosReglasAviso.resx y su .ca-ES.resx.
        // 72 → 71: el vacío del registro de cambios de Gobierno pasa a TextosCadenasInbound.resx.
        // 71 → 75 el 2026-12-25 SIN texto por migrar: son cuatro falsos positivos de ValidacionDocumento. «(var opcion in
        // Enum.GetValues» y «(var indice = 0; indice» son bucles de Razor; «Ctrl» es la inscripción de la tecla, igual en
        // cualquier idioma (como «Esc»), y «Enter» es el código de tecla de KeyboardEventArgs, que no se pinta.
        ["Inbound"] = 75,
        ["Integraciones"] = 83, // 84 → 83 el 2026-12-29 al localizar ErrorSuscripcion en TextosConexiones (es y ca-ES). Antes: 85 → 84 el 2026-12-26: el aviso de que no se pudo leer el catálogo de Conectores CAE pasa a TextosConexiones (es-ES y ca-ES). Antes: 86 → 85 el 2026-11-17 al extraer de Conexiones a CamposPropietarioBuzon los campos de propietario del buzón (cifra medida); 87 → 86 el 2026-11-17 al migrar a TextosConexiones.resx el aviso de «autenticacion» del callback (ErrorAutenticacion); 93 → 87 el 2026-11-10 al migrar a TextosConexiones.resx el subtítulo y el pie de Buzones; 91 → 93 el 2026-11-09 SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle (páginas InteractiveServer sin prerender); baja cuando el título se localice.
        ["Plantillas"] = 158, // 159 → 158 el 2026-11-14 (PR9): el tipo que produce la plantilla y la entradilla pasan a TextosDocumentos; «Quitar los filtros» sigue sin migrar. Antes: 158 → 159 el 2026-11-09 SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle (páginas InteractiveServer sin prerender); baja cuando el título se localice.
        ["Plataforma"] = 75, // 74 → 75 el 2026-11-30 (R-01) SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle al pasar a prerender: false; baja cuando el título se localice.
        ["Retencion"] = 85, // 86 → 85 el 2026-11-19 (plazo de conservación por Tenant propietario): la confirmación de ejecutar una propuesta de Documentos va a TextosRetencion.resx (con su .ca-ES.resx). Antes: 85 → 86 el 2026-11-09 SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle (páginas InteractiveServer sin prerender); baja cuando el título se localice.
        // 225 → 1 el 2026-09-23 al migrar la Feature a TextosSubcontratas.resx (también la
        // cabecera del Excel de exportación y los rótulos de EstadoSupervisionUi). Queda
        // «PDF · JPG · PNG», el FormatosTexto de la zona de evidencia de Subcontrata 360: son
        // los nombres de los formatos de fichero admitidos, iguales en cualquier idioma (no se
        // localizan, como las siglas oficiales de TiposDocumento).
        ["Subcontratas"] = 1,
        // 149 → 6 el 2026-09-23 al migrar la Feature a TextosTiposDocumento.resx. Quedan:
        // «ITA», «RNT» y «RLC», las siglas oficiales de las opciones de PerfilDocumentoOficial
        // (nombre propio del documento de la Administración, igual en cualquier idioma: no se
        // localizan), y 3 falsos positivos del detector de markup, que toma por texto lo que hay
        // entre el «>» de <CampoSelect …> y el «<» del genérico de
        // «ValorChanged="v => _ambito = Enum.Parse<AmbitoAplicacion>(v)"» (y los de _requerido
        // y _naturaleza). No se reescriben las lambdas para esquivar la heurística.
        ["TiposDocumento"] = 5, // El bloque del selector de ámbito ya no se cuenta como texto de pantalla.
        // 193 → 13 el 2026-09-23 al migrar la Feature a TextosTrabajadores.resx (13 → 12 el 2026-10-02: D-22 sustituye
        // la comparación «!= EstadoDocumento.Vigente» del markup de Trabajador 360 por métodos del código). Quedan:
        // «DNI» (sigla oficial del documento de la Administración: no se localiza; cuenta como atributo
        // —Title/Etiqueta—; el «DNI:» de Trabajador 360 desapareció el 2026-10-18 al pasar a «DNI x» localizado);
        // «Documentación», cabecera de la exportación trabajadores.xlsx (contrato de datos del
        // fichero, igual que el resto de sus columnas, que el detector no ve por no llevar tilde);
        // y falsos positivos del detector de markup: «.ToString("dd/MM/yyyy")» tras
        // «@gestion.CreadoEnUtc.EnHoraPeninsular()» y los trozos de los ternarios Razor
        // partidos en varias líneas («@(incidencias == 0», «? Textos["BadgeCompleto"]»… en Trabajador 360,
        // «0 ? Textos["BotonAsignarIgualmente"]» en Trabajadores.razor), cuyo
        // «>» de comparación toma por texto lo que sigue. No se reformatea para esquivar la heurística.
        // 12 → 11 el 2026-10-16: la alineación del listado con la maqueta retira un literal del markup.
        // 11 → 10 el 2026-10-18: Trabajador 360 deja de pintar el literal «DNI:».
        // 9 → 8 el 2026-10-28: «Asignar a centro» pasa al kit ModalFormulario y el «>» de comparación del texto del primario sale del markup.
        ["Trabajadores"] = 8,
        // 147 → 146 el 2026-09-26 (P1-E2b): el toast de reenvío de activación fallido va a TextosUsuarios.resx.
        ["Usuarios"] = 118, // 117 → 118 el 2026-11-19 (AF-01) SIN migrar: la explicación de la columna Alcance del rol «Control de acceso» es un literal más de CalcularAlcance, como las de los demás roles. // 116 → 117 el 2026-11-11 SIN migrar: el botón del correo de activación pasa de un enlace dentro del HTML a BotonCorreo.Html("Establecer mi contraseña", …), y ese literal suelto lo cuenta la heurística; los correos siguen sin localizar (es-ES/ca-ES de correos es otro incremento). Antes: 115 → 116 el 2026-11-09 SIN migrar a .resx: TituloDePaginaSinPrerender repite en C# el literal del PageTitle (páginas InteractiveServer sin prerender); baja cuando el título se localice. Antes: 132 → 115 el 2026-10-24 (integrar Flujos 14, alta y edición, en el listado nuevo): el pie del alta, el modal del enlace, la cabecera de la ficha y los estados de la lista van a TextosUsuarios. 144 → 132 el 2026-10-23 (listado nuevo con chips y «Agrupar»): los textos pasan a TextosUsuarios. 145 → 144 el 2026-10-21 (Ámbito efectivo con Empresas gestionadas): los textos de la explicación del alcance pasan a TextosUsuarios. 146 → 145 el 2026-10-09 (rótulo «Cliente») SIN migrar: «Cliente empresarial» pasa a «Cliente» y un literal de una sola palabra es invisible a la heurística; el texto sigue sin localizar. 147 → 146 el 2026-10-09 (H9): «El correo identifica la cuenta…» del formulario de edición pasa a TextosUsuarios («EditarCorreoNoSeCambiaAqui»). Antes: 146 → 147 el 2026-10-02 (resto D-07/D-27) SIN migrar: «1 Cliente empresarial» (recuento de la cartera) antes «1 cliente».
        // 112 → 10 el 2026-09-23: Visitas.razor(.cs) migrados a TextosVisitas.resx. Los 10
        // que quedan son las etiquetas estáticas de NivelUrgenciaVisitaUi y AntelacionVisitaUi,
        // que también pintan Dashboard (Inicio) y DashboardEjecutivo: migrarlas cambia la firma
        // de helpers compartidos entre Features y es un incremento propio.
        ["Visitas"] = 10,
        ["Web(raiz)"] = 4,
        ["Web/Api"] = 2,
        ["Web/Reportes"] = 5,
        ["Web/Services"] = 4, // 3 → 4 el 2026-11-11 SIN migrar: «Restablecer mi contraseña» pasa a ser el literal de BotonCorreo.Html en el correo de recuperación (antes iba dentro del HTML del correo y la heurística no lo veía). Antes, I-11a: el asunto de recuperación se traslada desde Components/Account sin añadir texto visible.
    };

    [Fact]
    public void Los_textos_sin_localizar_no_crecen_y_lo_migrado_aprieta_el_trinquete()
    {
        var medido = DetectorTextosSinLocalizar.MedirWeb(RaizWeb());

        // Control positivo del recorrido: si la enumeración de ficheros dejara
        // de encontrar la Web, todas las superficies saldrían a 0.
        medido.Should().ContainKey("Components/Legal",
            "el instrumento tiene que ver al menos los textos legales, que son markup puro");

        var discrepancias = medido.Keys.Union(Congelado.Keys)
            .OrderBy(s => s, StringComparer.Ordinal)
            .Select(s => (superficie: s,
                          actual: medido.TryGetValue(s, out var m) ? m.Total : 0,
                          congelado: Congelado.GetValueOrDefault(s)))
            .Where(d => d.actual != d.congelado)
            .ToList();

        var detalle = string.Join("\n", discrepancias.Select(d =>
            $"  {d.superficie}: medido {d.actual}, congelado {d.congelado}" +
            (d.actual > d.congelado && medido.TryGetValue(d.superficie, out var m)
                ? "\n" + string.Join("\n", m.Textos().Take(40).Select(t => "      «" + t + "»"))
                : "")));

        discrepancias.Should().BeEmpty(
            "cada superficie de Web tiene congelado su número de textos sin localizar. Si sube, " +
            "el texto nuevo va a un .resx (con su .ca-ES.resx) y se pinta con IStringLocalizer; " +
            "si baja porque has migrado, baja la cifra en 'Congelado' en este mismo commit. " +
            "Discrepancias (con los textos medidos cuando sube):\n" + detalle);
    }

    // Controles sintéticos: demuestran que cada familia de patrones casa lo
    // que dice casar. Separados de 'Congelado' a propósito: una lista que hace
    // a la vez de control positivo y de lista de techos se vuelve ciega.

    [Theory]
    [InlineData("<Boton Etiqueta=\"Guardar cambios\" />", "Guardar cambios")]
    [InlineData("<DrawerFormulario TextoGuardar=\"Guardar usuario\" />", "Guardar usuario")]
    [InlineData("<DrawerFormulario TextoCancelar=\"Volver atrás\" />", "Volver atrás")]
    [InlineData("<DrawerFormulario MotivoGuardarDeshabilitado=\"Falta el motivo\" />", "Falta el motivo")]
    [InlineData("<input placeholder=\"Buscar por nombre\" />", "Buscar por nombre")]
    [InlineData("<button aria-label=\"Cerrar panel\"></button>", "Cerrar panel")]
    [InlineData("<p>Sin resultados</p>", "Sin resultados")]
    [InlineData("<p>Hay @total documentos</p>", "Hay documentos")]
    [InlineData("<span>@(x ? \"Vigente\" : \"Caducado\")</span>", "Vigente")]
    // La entidad se ignora solo para exigir letras: el texto de alrededor cuenta.
    [InlineData("<p>Sin&nbsp;datos</p>", "Sin&nbsp;datos")]
    public void El_detector_ve_texto_de_interfaz_en_markup(string razor, string esperado)
    {
        DetectorTextosSinLocalizar.MedirRazor(razor).Textos().Should().Contain(esperado);
    }

    [Theory]
    [InlineData("ToastService.Mostrar(\"No pudimos guardar.\");", "No pudimos guardar.")]
    [InlineData("var t = $\"Documento caducado: {n}\";", "Documento caducado: {n}")]
    [InlineData("Estado.Vigente => \"Vigente\",", "Vigente")]
    [InlineData("return \"Revisión pendiente\";", "Revisión pendiente")]
    public void El_detector_ve_texto_de_interfaz_en_CSharp(string codigo, string esperado)
    {
        DetectorTextosSinLocalizar.MedirCs(codigo).Textos().Should().Contain(esperado);
    }

    [Theory]
    [InlineData("_logger.LogWarning(\"No se pudo guardar la cuenta\");")]
    [InlineData("throw new InvalidOperationException(\"No hay cuenta activa\");")]
    [InlineData("var css = \"btn btn-primary\";")]
    [InlineData("var ruta = \"/documentos/importar\";")]
    // Un comentario de línea completa no es interfaz.
    [InlineData("// Sin resultados todavía\nvar x = 1;")]
    public void El_detector_no_cuenta_lo_que_no_es_interfaz_en_CSharp(string codigo)
    {
        DetectorTextosSinLocalizar.MedirCs(codigo).Total.Should().Be(0);
    }

    [Theory]
    [InlineData("<div class=\"panel-lateral\"></div>")]
    [InlineData("@* Sin resultados todavía *@")]
    [InlineData("<style>.a { content: \"Sin datos\"; }</style>")]
    // Lo ya migrado no cuenta: el indexador del localizador es una expresión.
    [InlineData("<button>@Textos[\"IdiomaCambiar\"]</button>")]
    [InlineData("<p>@T[\"Hay\"] @Model.Total</p>")]
    [InlineData("@inject IStringLocalizer<TextosComunes> Textos\n<p>@Textos[\"Volver\"]</p>")]
    [InlineData("@if (x)\n{\n<br />\n}\nelse\n{\n<br />\n}")]
    // Una entidad HTML no es lenguaje aunque su nombre tenga letras.
    [InlineData("<a>@Textos[\"A\"]</a>\n&nbsp;·&nbsp;\n<a>@Textos[\"B\"]</a>")]
    public void El_detector_no_cuenta_lo_que_no_es_interfaz_en_markup(string razor)
    {
        DetectorTextosSinLocalizar.MedirRazor(razor).Total.Should().Be(0);
    }

    private static string RaizWeb()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        return actual is null
            ? throw new InvalidOperationException(
                "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory +
                " — este test necesita el árbol fuente del repositorio.")
            : Path.Combine(actual.FullName, "src", "CaeManager.Web");
    }
}

/// <summary>Cadenas distintas de una superficie, separadas por familia (la suma es el recuento del trinquete).</summary>
internal sealed class TextosDeSuperficie
{
    public HashSet<string> Atributos { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Markup { get; } = new(StringComparer.Ordinal);
    public HashSet<string> CSharp { get; } = new(StringComparer.Ordinal);

    public int Total => Atributos.Count + Markup.Count + CSharp.Count;

    public IEnumerable<string> Textos() =>
        Atributos.Concat(Markup).Concat(CSharp).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal);
}

/// <summary>
/// Detector léxico de texto de interfaz sin localizar. Regex en un solo sitio;
/// el prototipo que midió su precisión y cobertura vive con el inventario del
/// incremento, fuera de este repositorio.
/// </summary>
internal static class DetectorTextosSinLocalizar
{
    private const string Letra = "A-Za-zÁÉÍÓÚÜÑáéíóúüñ";
    private const string Vacia = "(?:a|tu|te|le|mi|de|del|la|las|el|los|en|no|se|un|una|por|con|para|al|que|sin|ya|hay|su|sus|es|lo|o|y)";

    private static readonly Regex AtributoRazor = new(
        @"(?<![\w\-:@])(?:Etiqueta|EtiquetaGrupo|EtiquetaNavegacion|Titulo|Subtitulo|Descripcion|Mensaje|" +
        @"MensajeError|Kicker|Texto|TextoVacio|TextoTodos|TextoCrear|TextoAccionFinal|TextoBotonConfirmar|" +
        @"Marcador|Explicacion|FormatosTexto|Leyenda|Pista|Seccion|ErrorAdjuntos|ErrorConfirmar|Label|Title|" +
        @"Placeholder|Text|Tooltip|HelperText|aria-label|aria-description|title|placeholder|alt|label)" +
        @"\s*=\s*""(?<v>[^""@]*[" + Letra + @"]{2}[^""@]*)""",
        RegexOptions.Compiled);

    /// <summary>
    /// Textos que el kit DrawerFormulario pinta como texto de un botón o como su title (S12). Cuentan como MARKUP, no como atributo:
    /// son el mismo «Guardar»/«Cancelar» que antes se escribía entre las etiquetas del botón, y así se deduplican con él. Sin esta
    /// regla, pasar el texto del markup a TextoGuardar="…" bajaba la cifra de la pantalla sin localizar nada (blind spot medido al migrar
    /// Usuarios: 147 → 145 sin tocar un .resx).
    /// </summary>
    private static readonly Regex AtributoDeKit = new(
        @"(?<![\w\-:@])(?:TextoGuardar|TextoCancelar|MotivoGuardarDeshabilitado|MotivoCargando)\s*=\s*""(?<v>[^""@]*[" + Letra + @"]{2}[^""@]*)""",
        RegexOptions.Compiled);

    private static readonly Regex TextoRazor = new(
        @">(?<t>[^<>{}]*[" + Letra + @"]{2}[^<>{}]*)<", RegexOptions.Compiled);

    /// <summary>
    /// Expresiones Razor dentro de una línea de texto: se borran antes de exigir
    /// letras. Incluye los indexadores (<c>@Textos["Clave"]</c>): sin ellos, el
    /// texto ya migrado seguiría contando como sin localizar.
    /// </summary>
    private static readonly Regex ExpresionRazor = new(
        @"@\((?:[^()]|\((?:[^()]|\([^()]*\))*\))*\)|@[A-Za-z_][\w.]*(?:\([^()]*\)|\[[^\[\]]*\])*", RegexOptions.Compiled);

    /// <summary>Líneas de "texto" que son C# residual de cuerpos <c>@if</c>/<c>@switch</c>.</summary>
    private static readonly Regex TextoDescartado = new(
        @"^\s*(?:case\s[^:]*:|default:|break;|else\b.*|\}|\{)\s*$", RegexOptions.Compiled);

    private static readonly Regex LiteralCs = new(
        @"(?<![\w""])\$?@?""(?=(?:[^""\\\r\n]|\\.)*[" + Letra + @"]{2})(?<t>(?:[^""\\\r\n]|\\.)*?" +
        @"(?:[áéíóúñÁÉÍÓÚÑ¿¡]|\b" + Vacia + @"\s[" + Letra + @"]|\b[A-ZÁÉÍÓÚÑ][a-záéíóúñ]+\s[" + Letra + @"]{2,})" +
        @"(?:[^""\\\r\n]|\\.)*)""",
        RegexOptions.Compiled);

    private static readonly Regex EtiquetaCs = new(
        @"(?:=>|\?|:|return)\s*\$?""(?<t>[A-ZÁÉÍÓÚÑ][a-záéíóúñ]{2,})""", RegexOptions.Compiled);

    /// <summary>C# embebido en markup: el literal cuenta solo si lo precede algo que abre una expresión.</summary>
    private static readonly Regex PrefijoCsEnMarkup = new(@"(?:[(,?:]|=>|=\s|return\s)\s*$", RegexOptions.Compiled);

    private static readonly Regex SentenciaExcluida = new(
        @"\bthrow\s+new\s+\w*Exception\b|Console\.\w+\(|" +
        @"\bLog(?:Information|Warning|Error|Debug|Critical|Trace)\s*\(|\b_?logger\.|" +
        @"\[(?:GeneratedRegex|Route|Http\w+|SupplyParameterFrom\w+)\b|Regex\s*\(",
        RegexOptions.Compiled);

    private static readonly Regex DosLetras = new("[" + Letra + "]{2}", RegexOptions.Compiled);

    /// <summary>
    /// Entidades HTML (<c>&amp;nbsp;</c>, <c>&amp;#160;</c>…): se borran antes de
    /// exigir letras, porque el nombre de la entidad no es texto de interfaz.
    /// </summary>
    private static readonly Regex EntidadHtml = new(@"&(?:[A-Za-z]+|#\d+|#x[0-9A-Fa-f]+);", RegexOptions.Compiled);
    private static readonly Regex Espacios = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex ComentarioRazor = new(@"@\*.*?\*@", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex ComentarioHtml = new(@"<!--.*?-->", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex EstiloOScript = new(@"<(style|script)\b.*?</\1>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    /// <summary>
    /// Directivas Razor de una línea. Un genérico (<c>@inject IStringLocalizer&lt;TextosComunes&gt; Textos</c>)
    /// parece una etiqueta HTML, y lo que la sigue se leería como texto de interfaz.
    /// </summary>
    private static readonly Regex DirectivaRazor = new(
        @"^[^\S\n]*@(?:inject|using|implements|inherits|attribute|typeparam|page|layout|rendermode|namespace|preservewhitespace)\b.*$",
        RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex ComentarioLineaCs = new(@"^\s*//.*$", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex ComentarioBloqueCs = new(@"/\*.*?\*/", RegexOptions.Compiled | RegexOptions.Singleline);

    public static Dictionary<string, TextosDeSuperficie> MedirWeb(string raizWeb)
    {
        var porSuperficie = new Dictionary<string, TextosDeSuperficie>(StringComparer.Ordinal);

        foreach (var archivo in Directory.EnumerateFiles(raizWeb, "*.*", SearchOption.AllDirectories)
                     .Where(a => a.EndsWith(".razor", StringComparison.Ordinal) || a.EndsWith(".cs", StringComparison.Ordinal))
                     .Where(a => !Path.GetRelativePath(raizWeb, a)
                         .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                         .Any(parte => parte is "bin" or "obj")))
        {
            var superficie = Superficie(Path.GetRelativePath(raizWeb, archivo).Replace('\\', '/'));
            if (!porSuperficie.TryGetValue(superficie, out var textos))
                porSuperficie[superficie] = textos = new TextosDeSuperficie();

            var contenido = File.ReadAllText(archivo);
            if (archivo.EndsWith(".razor", StringComparison.Ordinal))
                MedirRazor(contenido, textos);
            else
                MedirCs(contenido, textos);
        }

        return porSuperficie.Where(p => p.Value.Total > 0).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
    }

    public static TextosDeSuperficie MedirRazor(string contenido) => MedirRazor(contenido, new TextosDeSuperficie());

    public static TextosDeSuperficie MedirCs(string contenido) => MedirCs(contenido, new TextosDeSuperficie());

    /// <summary>
    /// <c>Features/X/…</c> → <c>X</c>; <c>Components/X/…</c> → <c>Components/X</c>;
    /// <c>Components/…</c> suelto → <c>Components(raiz)</c>; otra carpeta → <c>Web/X</c>;
    /// fichero en la raíz → <c>Web(raiz)</c>.
    /// </summary>
    private static string Superficie(string relativa)
    {
        var partes = relativa.Split('/');
        return partes switch
        {
            ["Features", var feature, _, ..] => feature,
            ["Components", var carpeta, _, ..] => "Components/" + carpeta,
            ["Components", _] => "Components(raiz)",
            [var carpeta, _, ..] => "Web/" + carpeta,
            _ => "Web(raiz)",
        };
    }

    private static TextosDeSuperficie MedirRazor(string contenido, TextosDeSuperficie textos)
    {
        var limpio = Normalizar(contenido);
        limpio = ComentarioRazor.Replace(limpio, "");
        limpio = ComentarioHtml.Replace(limpio, "");
        limpio = EstiloOScript.Replace(limpio, "");
        limpio = DirectivaRazor.Replace(limpio, "");

        var inicioCodigo = limpio.IndexOf("@code", StringComparison.Ordinal);
        var markup = inicioCodigo >= 0 ? limpio[..inicioCodigo] : limpio;
        var codigo = inicioCodigo >= 0 ? limpio[inicioCodigo..] : "";

        foreach (Match m in AtributoRazor.Matches(markup))
            textos.Atributos.Add(m.Groups["v"].Value.Trim());

        foreach (Match m in AtributoDeKit.Matches(markup))
            textos.Markup.Add(m.Groups["v"].Value.Trim());

        foreach (Match m in TextoRazor.Matches(markup))
        {
            foreach (var linea in m.Groups["t"].Value.Split('\n'))
            {
                var texto = Espacios.Replace(ExpresionRazor.Replace(linea, " "), " ").Trim();
                if (texto.Length > 0 && DosLetras.IsMatch(EntidadHtml.Replace(texto, " ")) && !TextoDescartado.IsMatch(texto))
                    textos.Markup.Add(texto);
            }
        }

        foreach (var sentencia in markup.Split(';'))
        {
            if (SentenciaExcluida.IsMatch(sentencia)) continue;
            foreach (Match m in LiteralCs.Matches(sentencia))
            {
                var inicio = Math.Max(0, m.Index - 12);
                if (PrefijoCsEnMarkup.IsMatch(sentencia[inicio..m.Index]))
                    textos.CSharp.Add(m.Groups["t"].Value);
            }
            foreach (Match m in EtiquetaCs.Matches(sentencia))
                textos.CSharp.Add(m.Groups["t"].Value);
        }

        return MedirCs(codigo, textos, yaNormalizado: true);
    }

    private static TextosDeSuperficie MedirCs(string codigo, TextosDeSuperficie textos, bool yaNormalizado = false)
    {
        var limpio = yaNormalizado ? codigo : Normalizar(codigo);
        limpio = ComentarioLineaCs.Replace(limpio, "");
        limpio = ComentarioBloqueCs.Replace(limpio, "");

        foreach (var sentencia in limpio.Split(';'))
        {
            if (SentenciaExcluida.IsMatch(sentencia)) continue;
            foreach (Match m in LiteralCs.Matches(sentencia))
                textos.CSharp.Add(m.Groups["t"].Value);
            foreach (Match m in EtiquetaCs.Matches(sentencia))
                textos.CSharp.Add(m.Groups["t"].Value);
        }

        return textos;
    }

    /// <summary>
    /// Finales de línea a <c>\n</c>: con <c>core.autocrlf=true</c> el árbol de
    /// Windows tiene CRLF y el de CI LF, y el recuento no puede depender de eso
    /// (el <c>$</c> multilínea de .NET no se detiene antes de un <c>\r</c>).
    /// </summary>
    private static string Normalizar(string contenido) => contenido.Replace("\r\n", "\n");
}
