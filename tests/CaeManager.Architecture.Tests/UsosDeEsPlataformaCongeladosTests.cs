using System.Text;
using System.Text.RegularExpressions;
using CaeManager.Domain.Tenants;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <b>Los sitios que dependen de <c>Tenant.EsPlataforma</c> son exactamente estos, y
/// solo pueden decrecer.</b>
///
/// <para>
/// A4 es un <b>trinquete inicial</b> (decisión D-1, opción b): se congela la lista
/// antes de que B y C empiecen, no después. El motivo no es teórico —
/// <c>RetiradaTenantDemoService</c> apareció como consumidor nuevo entre el informe
/// de readiness y hoy, sin que nada lo dijera—. Cada retirada de B o de C tendrá que
/// pasar por esta lista; esa fricción es el producto, no un efecto secundario.
/// </para>
///
/// <para>
/// <b>La propiedad vigilada no es "el texto aparece N veces".</b> Es: <i>el conjunto de
/// sitios de <c>src/</c> que dependen del flag —por lectura, escritura, nombre o
/// metadatos— es exactamente el enumerado, con su categoría y su motivo</i>. Por eso hay
/// tres instrumentos con puntos ciegos distintos, y por eso la comparación es de
/// <b>igualdad</b>, nunca de umbral.
/// </para>
///
/// <para>
/// <b>Por qué igualdad y no <c>&lt;=</c>.</b> Un umbral deja morir entradas en silencio:
/// una retirada de B que no actualiza la lista pasaría en verde, y la lista seguiría
/// afirmando una revisión que ya no corresponde al código. La auditoría de ratchets del
/// 2026-08-23 encontró exactamente eso en 13 de 14 ratchets — nunca fallaban porque no
/// miraban. Aquí el rojo por <b>defecto</b> de apariciones es tan válido como el rojo por
/// exceso. Si esto molesta, la respuesta es actualizar la lista en el mismo commit que
/// retira el uso, no aflojar la comparación.
/// </para>
///
/// <para>
/// <b>Por qué la clave no lleva número de línea.</b> Los números churnean con cualquier
/// edición y convertirían el ratchet en ruido que se aprende a re-sellar sin leer. Van en
/// el motivo, como documentación de dónde mirar.
/// </para>
///
/// <para>
/// <b>Por qué se cuentan también los comentarios.</b> Editar un <c>&lt;summary&gt;</c> que
/// menciona el flag pondrá esto en rojo, y es coste real. Filtrarlos exigiría un parser
/// que distinga comentario de código y que, cuando se equivoque, falle <b>hacia verde</b>
/// y en silencio — además de reintroducir el juicio de forma que es el cuarto modo de
/// fallo de aquella auditoría. Varios de esos comentarios documentan <b>por qué NO</b> se
/// consulta el flag, que es justo lo que B y C necesitan leer antes de tocar nada.
/// </para>
///
/// <para>
/// <b>Convivencia con <see cref="RaizDeBootstrapConUnSoloConsumidorTests"/>.</b> Aquél
/// prohíbe el flag en <b>un fichero concreto</b>, la apertura de sesión privilegiada, que
/// no aparece en esta lista (cero apariciones). No hay solapamiento ni contradicción:
/// reintroducirlo allí pondría los dos en rojo, con mensajes distintos y ambos correctos.
/// Este ratchet <b>no</b> debe absorber aquella aserción — duplicarla la debilitaría al
/// dejar de estar acotada al fichero que importa.
/// </para>
///
/// <para>
/// <b>Lo que este ratchet NO demuestra</b>, para que nadie lo dé por demostrado:
/// (1) que los cinco usos de autoridad sean <i>correctos</i> — congela que existan y que
/// sean cinco, no que autoricen bien; (2) que no exista autoridad equivalente por otra vía
/// — reconstruir "es el tenant #1" comparando contra <c>TenantSeedData.IdPorDefecto</c>
/// no se vería aquí, y es justo lo que <c>Tenant</c> dice evitar a propósito; (3) nada
/// sobre SQL vivo en la base (políticas RLS, vistas, triggers que consulten la columna);
/// (4) un acceso por reflexión con el nombre <i>calculado en tiempo de ejecución</i>;
/// (5) nada sobre <c>tests/</c>, que queda fuera por definición de la propiedad —
/// "ningún consumidor de producción nuevo"—, no por descuido; (6) la granularidad es de
/// fichero, así que sustituir un uso de autoridad por otro dentro del mismo fichero
/// mantiene el conteo y pasa en verde. Es un hueco, no una virtud.
/// </para>
/// </summary>
public class UsosDeEsPlataformaCongeladosTests
{
    private enum CategoriaUso
    {
        /// <summary>Decide quién puede hacer algo. Es lo que B y C tienen que retirar.</summary>
        Autoridad,

        /// <summary>Regla de negocio sobre suscripciones. No autoriza a nadie.</summary>
        ReglaComercial,

        /// <summary>Mitad negativa de un fallo cerrado: impide, no concede.</summary>
        Guarda,

        /// <summary>Dice en qué Tenant se escribe algo de la propia plataforma. No autoriza a nadie.</summary>
        DestinoDeEscritura,

        /// <summary>Siembra y arranque.</summary>
        Bootstrap,

        /// <summary>La propiedad misma y sus mutadores.</summary>
        Portador,

        /// <summary>Solo texto. Varios documentan por qué NO se consulta el flag.</summary>
        Comentario,

        /// <summary>Migración escrita a mano, no generada.</summary>
        MigracionManual,
    }

    private sealed record EntradaBlanca(int Apariciones, CategoriaUso Categoria, string Motivo);

    /// <summary>
    /// Identificadores vigilados. Son disjuntos como texto: <c>MarcarComoPlataforma</c> y
    /// <c>DejarDeSerPlataforma</c> no contienen <c>EsPlataforma</c> como subcadena, así que
    /// cada uno suma por separado y una línea puede aportar dos apariciones.
    ///
    /// <para>
    /// <c>DejarDeSerPlataforma</c> <b>ya no existe</b> —A4.2 lo retiró por código muerto— y
    /// aun así se sigue vigilando <b>a propósito</b>: hoy aporta cero, y el día que alguien
    /// lo reintroduzca el conteo subirá y esto se pondrá rojo. Quitarlo del patrón sería
    /// perder la guarda contra su resurrección justo después de haberlo retirado.
    /// </para>
    /// </summary>
    private static readonly Regex Patron = new(
        @"\b(EsPlataforma|MarcarComoPlataforma|DejarDeSerPlataforma)\b", RegexOptions.Compiled);

    private static readonly string[] ExtensionesVigiladas =
        [".cs", ".razor", ".cshtml", ".sql", ".json", ".csproj", ".yml"];

    /// <summary>
    /// Medido el 2026-08-29: <b>22 ficheros, 34 apariciones</b>. Eran 36 sobre
    /// <c>2e463b1d</c>, antes de que A4.2 retirase <c>DejarDeSerPlataforma</c> y sus dos
    /// apariciones.
    /// Actualizado 2026-09-04 (HO-035-02, REC-035): <b>23 ficheros, 35 apariciones</b> —
    /// nuevo <c>RegistrarInstruccionTratamientoIaTenantPropietarioCommand.cs</c>
    /// (1 aparición, <see cref="CategoriaUso.ReglaComercial"/>, mismo criterio que
    /// <c>RegistrarSuscripcionTenantCommand</c>).
    /// Actualizado 2026-09-11 (hallazgo Codex, resincronización/webhook de Stripe):
    /// <b>24 ficheros, 36 apariciones</b> — nuevo <c>TenantComercialExtensions.cs</c>
    /// (1 aparición, <see cref="CategoriaUso.ReglaComercial"/>). Es el único fichero nuevo:
    /// los dos consumidores nuevos del criterio (la resincronización manual y el webhook)
    /// llaman a <c>EsSuscribible()</c> y no aparecen aquí.
    /// Actualizado 2026-09-16 (hueco declarado en PR #651 — visibilidad de Delegaciones.razor
    /// no contrastada con la autorización real de cada comando): <b>24 ficheros, 37
    /// apariciones</b>. Se retira la mitad de <see cref="CategoriaUso.Autoridad"/> de
    /// <c>AbrirAccesoSoporteCommand.cs</c> y <c>CerrarAccesoSoporteCommand.cs</c> (−1 cada
    /// una: el predicado inline <c>t.EsPlataforma</c> se extrajo a un único punto de verdad,
    /// <c>AutorizacionAccesoSoporte.cs</c>, +2 — comentario y el mismo predicado ahora
    /// centralizado) para que <c>EsTenantOrigenPlataformaQuery.cs</c> (+1, únicamente en
    /// comentario, <see cref="CategoriaUso.Comentario"/> — mismo tratamiento que
    /// <c>EsAdministradorPlataformaQuery.cs</c>) pueda exponer a la vista exactamente esa
    /// mitad del criterio sin reimplementarla. Neto por fichero: −2 (los dos comandos) +2
    /// (los dos nuevos) = 24 sin cambio; neto por aparición: −1 −1 +2 +1 = +1, de 36 a 37.
    /// Actualizado 2026-09-23 (incremento 1b del aprovisionamiento — el Administrador del
    /// Tenant propietario autoriza a un Operador CAE externo): <b>28 ficheros, 42
    /// apariciones</b>. Recontado sobre el diccionario antes de sumar: la cifra de arriba ya
    /// no era la suya — #759 (<c>VistaDemoActual.cs</c>) y #768 (los dos consumidores del alta
    /// de Operadores CAE externos) añadieron entradas sin cuadrarla, y el árbol estaba en 27
    /// ficheros y 41 apariciones. Nuevo <c>OperadorCaeExternoElegible.cs</c> (+1,
    /// <see cref="CategoriaUso.Guarda"/>): el mismo criterio que ya aplica
    /// <c>CrearTenantPropietarioDeOperadorCaeExternoCommand.cs</c>, extraído a un predicado
    /// que comparten el comando de autorización y la consulta que resuelve el candidato.
    /// Actualizado 2026-09-23 (segunda vez — hallazgo de Codex sobre el propio incremento
    /// 1b, revisión previa a la PR #828): <b>30 ficheros, 46 apariciones</b>. La consulta
    /// que resuelve el Tenant propietario autorizante preguntaba la autoridad de forma
    /// reflexiva, contra el propio Tenant de origen de quien pregunta, sin excluir el
    /// Tenant de plataforma: si el Administrador inicial de TALVEG usaba la pantalla, la
    /// coincidencia trivial (su Tenant de origen es el mismo que el candidato) pasaba la
    /// autorización sin que <c>EsPlataforma</c> entrara en juego. Nuevas entradas:
    /// <c>AutorizarOperadorCaeExternoQueries.cs</c> (+3: dos comentarios y el
    /// <c>.Select(t =&gt; t.EsPlataforma)</c> real que corta la reflexividad) y
    /// <c>CrearDelegacionTenantCommand.cs</c> (+1: la misma exclusión repetida en el
    /// comando, que es quien escribe de verdad — defensa en profundidad, no depender solo
    /// de que la consulta se comporte). Neto: +2 ficheros, +4 apariciones, de 28/42 a
    /// 30/46.
    /// Actualizado 2026-09-23 (tercera vez — ronda 2 de Codex sobre el delta del commit
    /// 2830297e, esfuerzo alto): <b>31 ficheros, 48 apariciones</b>. Mismo hallazgo, un
    /// tercer sitio: <c>ReactivarDelegacionTenantCommand.cs</c> compartía predicado con
    /// <c>PuedeGestionarDelegacionesAsync</c> pero no comprobaba <c>EsPlataforma</c>, así
    /// que una <c>DelegacionTenant</c> heredada con el Tenant de plataforma como Cliente
    /// Delegante podía reactivarse y reabrir operación externa sobre TALVEG. Nueva
    /// entrada: <c>ReactivarDelegacionTenantCommand.cs</c> (+2: un comentario y el
    /// <c>.Select(t =&gt; t.EsPlataforma)</c> real, mismo patrón que
    /// <c>AutorizarOperadorCaeExternoQueries.cs</c>). Neto: +1 fichero, +2 apariciones, de
    /// 30/46 a 31/48.
    /// Actualizado 2026-09-23 (cuarta vez — barrido pedido por el Orquestador Gen2 tras la
    /// tercera aparición del mismo patrón, antes de gastar una ronda 3 de Codex en
    /// encontrarlo): <b>32 ficheros, 49 apariciones</b>. Un cuarto sitio, mismo hallazgo:
    /// <c>CrearAsignacionOperadorDelegadoCommand.cs</c> también llama a
    /// <c>PuedeGestionarDelegacionesAsync</c> contra <c>delegacion.TenantClienteId</c> sin
    /// excluir el Tenant de plataforma. Nueva entrada: <c>CrearAsignacionOperadorDelegadoCommand.cs</c>
    /// (+1: solo el <c>.Select(t =&gt; t.EsPlataforma)</c> real — el comentario nuevo no repite
    /// el nombre del identificador). Barridos y descartados por no aplicar: <c>DesactivarDelegacionTenantCommand.cs</c>
    /// y <c>RevocarAsignacionOperadorDelegadoCommand.cs</c> comparten <c>DelegacionAdministrablePorElUsuarioAsync</c>,
    /// que compara el tenant de origen directamente contra <c>TenantConsultoraId</c> o
    /// <c>TenantClienteId</c> — sin pasar por el predicado reflexivo, y es la acción
    /// protectora (revocar), no la que concede. Neto: +1 fichero, +1 aparición, de 31/48 a
    /// 32/49.
    /// Actualizado 2026-09-23 (P11, fusionado desde <c>origin/main</c> — capacidad explícita
    /// <c>Tenant.PuedeActuarComoOperadorCaeExterno</c>, que sustituye para TODO el sistema el
    /// criterio interino <c>PerfilVocabulario == Consultora &amp;&amp; !EsPlataforma</c>, este
    /// incremento incluido: <c>OperadorCaeExternoElegible.Predicado</c> pasa a comprobar la
    /// capacidad explícita en vez del perfil). <c>Tenant.cs</c> pasa de 5 a 8 (+3, todas
    /// <see cref="CategoriaUso.Comentario"/>: el nuevo campo documenta el criterio interino
    /// que sustituye —menciona <c>EsPlataforma</c> dos veces— y su mutador documenta que
    /// sigue el mismo criterio que <c>MarcarComoPlataforma</c>). Nuevo fichero,
    /// <c>20260923134849_AgregarCapacidadOperadorCaeExternoATenant.cs</c> (+1 fichero, +2
    /// apariciones, <see cref="CategoriaUso.MigracionManual"/>): el backfill consulta
    /// <c>EsPlataforma</c> en el <c>WHERE</c> del <c>UPDATE</c> para no conceder la
    /// capacidad nueva al tenant de plataforma. Ningún fichero de este incremento pierde
    /// apariciones de <c>EsPlataforma</c> por el cambio de predicado —<c>!t.EsPlataforma</c>
    /// se conserva igual en los cinco sitios de Guarda—, pero <c>OperadorCaeExternoElegible.cs</c>
    /// gana +1: el comentario nuevo que documenta el criterio interino retirado (perfil
    /// Consultora) lo cita entre paréntesis, y ese texto contiene el identificador vigilado.
    /// Neto sobre 32/49: +1 fichero (la migración), +5 apariciones de P11 (Tenant.cs +3,
    /// migración +2) y +1 aparición propia de esta fusión (el comentario citado arriba), de
    /// 32/49 a <b>33 ficheros, 55 apariciones</b>.
    /// Actualizado 2026-09-26 (ADR-011 § 8.7, punto 3: restablecimiento de 2FA por Soporte
    /// TALVEG). Nuevo fichero, <c>20260925203337_RestablecimientoSegundoFactorPorSoporte.cs</c>
    /// (+1 fichero, +2 apariciones, <see cref="CategoriaUso.MigracionManual"/>): la función
    /// SECURITY DEFINER exige que la cuenta que ejerce la sesión sea de un tenant de
    /// plataforma. Solo restringe —niega a quien no lo es—; nunca concede. De 33/55 a
    /// <b>34 ficheros, 57 apariciones</b>.
    /// Actualizado 2026-09-26 (ADR-011 § 8.7.3: serialización del Administrador único).
    /// Nuevo fichero, <c>20260926032940_SerializarAdministradorUnicoEnRestablecimiento.cs</c>
    /// (+1 fichero, +4 apariciones, <see cref="CategoriaUso.MigracionManual"/>): redefine la
    /// misma función con <c>CREATE OR REPLACE</c> en Up y la restaura en Down, así que el
    /// comentario y el predicado de arriba aparecen dos veces. Sigue solo restringiendo.
    /// De 34/57 a <b>35 ficheros, 61 apariciones</b>.
    /// Actualizado 2026-10-23 (claves de API fuera de la Sesión Privilegiada):
    /// <c>GenerarClaveApiCommand.cs</c> deja de usar <c>EsPlataforma</c> como autoridad
    /// —pasa a <c>IAutorizacionAdminPlataforma</c>— y sale de la lista (−1 fichero, −1
    /// aparición de autoridad). De 35/61 a <b>34 ficheros, 60 apariciones</b>.
    /// </para>
    ///
    /// <para>
    /// Actualizado 2026-10-31: <c>RevocarClaveApiCommand</c> deja de usar el flag y exige
    /// concesión AdminPlataforma (-1 fichero, -1 aparición de autoridad). De 34/60 a
    /// <b>33 ficheros, 59 apariciones</b>.
    /// </para>
    ///
    /// <para>
    /// Actualizado 2026-11-20 (D-6 b, R-3): <c>ObtenerConversacionesUnificadasQuery.cs</c> entra con una guarda (+1
    /// fichero, +1 aparición de guarda). Al cuadrar la suma se contó el diccionario entero en vez de sumar a la cifra
    /// anterior, y no casaba: en origin/main ya eran 52 ficheros y 96 apariciones, así que la cifra de arriba estaba
    /// desalineada antes de este cambio. Con esta entrada, <b>53 ficheros, 97 apariciones</b>.
    /// </para>
    ///
    /// <para>
    /// Actualizado 2026-11-20 (D-6 b, R-4): esa guarda pasa, sin cambiar, de <c>ObtenerConversacionesUnificadasQuery.cs</c> a
    /// <c>EntradaVistaUnificada.cs</c>, la entrada común de la lista y del selector. Mismo recuento: <b>53 ficheros, 97
    /// apariciones</b>.
    /// </para>
    ///
    /// <para>
    /// Actualizado 2026-12-02 (B-07a, cotejo de CIF del alta de una Empresa contratista): nueva migración
    /// <c>20261202202323_AnadeCotejoCifInbound.cs</c>, +1 fichero y +1 aparición, un predicado que excluye los Tenants de
    /// plataforma de la búsqueda. Contado el diccionario entero: <b>54 ficheros, 98 apariciones</b>.
    /// </para>
    ///
    /// <para>
    /// Actualizado 2026-12-26 (avisos de la vigilancia normativa del BOE): <c>VigilanciaNormativaBoeHostedService.cs</c>, +1
    /// fichero y +1 aparición, categoría nueva <see cref="CategoriaUso.DestinoDeEscritura"/>. Contado el diccionario entero,
    /// que ya estaba en 55 y 99: <b>56 ficheros, 100 apariciones</b>.
    /// </para>
    ///
    /// <para>
    /// Cada entrada se leyó una a una; el conteo <b>no</b> se ajustó a lo que salió del
    /// escaneo — eso es precisamente cómo mueren estos ratchets. Así se explicó, por
    /// ejemplo, que <c>Tenant.cs</c> aportara 7 y no 4: las líneas del mutador contienen
    /// dos identificadores vigilados cada una.
    /// </para>
    ///
    /// <para>
    /// <b>Este número se mantiene a mano y ninguna aserción lo lee.</b> Si se desalinea del
    /// árbol —pasó en A4.2, que actualizó la entrada de <c>Tenant.cs</c> y olvidó esta
    /// cifra— el ratchet sigue siendo correcto, pero el instrumento estaría declarando un
    /// total que ya no es el suyo. Al cambiar cualquier entrada, cuadra también esta suma.
    /// </para>
    /// </summary>
    private static readonly Dictionary<string, EntradaBlanca> Autorizados = new()
    {
        // ── AUTORIDAD ─────────────────────────────────────────────────────────────
        // Comparten predicado y lo evalúan contra el tenant de ORIGEN, nunca
        // contra ITenantActual: quien ya opera un tenant ajeno podría usar el workspace
        // activo para abrirse acceso a otros.
        ["src/CaeManager.Application/Tenants/AutorizacionAccesoSoporte.cs"] =
            new(2, CategoriaUso.Autoridad,
                ":8 comentario y :28 predicado real (t.EsPlataforma) — único punto de verdad extraído el " +
                "2026-09-16 de AbrirAccesoSoporteCommand.cs y CerrarAccesoSoporteCommand.cs (que antes " +
                "llevaban el predicado inline, 1 aparición cada uno, y ya no aparecen en esta lista: quedaron " +
                "en 0). Lo retira el bloque B junto con los dos comandos que lo llaman"),
        ["src/CaeManager.Application/Tenants/Queries/ObtenerActividadSoporte/ObtenerActividadSoporteQuery.cs"] =
            new(1, CategoriaUso.Autoridad,
                ":109 (vía por Delegación de Tenant de Soporte), en OR con la vía del cliente visitado. B " +
                "reescribe el predicado por concesión propia. AVISO: D-6 obliga a conservar la rama del " +
                "cliente, y ESTE RATCHET NO LO COMPRUEBA — solo cuenta el flag. La rama del Tenant propietario visitado la cubren " +
                "desde la issue #2016 ObtenerActividadSoporteQueryTests (Application) y " +
                "ActividadSoporteDelTenantPropietarioBajoRuntimeTests (integración); la rama de plataforma " +
                "sigue sin test propio. No leas esta entrada como cobertura de ninguna de las dos"),

        // ── REGLA COMERCIAL ───────────────────────────────────────────────────────
        ["src/CaeManager.Application/Common/GateComercialTenantBehavior.cs"] =
            new(3, CategoriaUso.ReglaComercial,
                "Proyección, exención y exclusión en la comprobación del Tenant de origen suspendido — TRES " +
                "apariciones en el mismo fichero, que es exactamente por lo que esta lista lleva conteo y no " +
                "solo ruta. La tercera es de C-09 y no concede nada: solo evita que un origen de plataforma " +
                "cuente como suspendido, igual que la exención. D-4 (d) retira las exenciones sin " +
                "compensación: el tenant #1 nace en SinSuscripcion, que ya pasa el gate"),
        ["src/CaeManager.Application/Configuracion/AutoridadSeguridadAcceso.cs"] =
            new(1, CategoriaUso.Guarda,
                ":44 impide cambiar la seguridad de acceso del Tenant de plataforma: no concede nada, solo " +
                "evita rebajar el plazo o la exigencia de los Actores de Plataforma TALVEG"),
        ["src/CaeManager.Application/Cumplimiento/AceptacionContractual/AceptacionFueraDelAlta.cs"] =
            new(1, CategoriaUso.Guarda,
                "#2009, D-6: una cuenta del Tenant de plataforma (Actor de Plataforma TALVEG) no tiene documentos " +
                "contractuales pendientes ni los acepta: no concede nada, solo deniega"),
        ["src/CaeManager.Application/Plataforma/Commands/CambiarSegundoFactorDelTenantPorPlataforma/CambiarSegundoFactorDelTenantPorPlataformaCommand.cs"] =
            new(2, CategoriaUso.Guarda,
                ":99-100 (comentario y predicado) rechazan un Tenant de plataforma como objetivo del ajuste del segundo " +
                "factor por Sesión Privilegiada (decisiones del 2026-11-08): no concede nada, solo evita rebajar la " +
                "exigencia de los Actores de Plataforma TALVEG. La función de la base lo vuelve a comprobar"),
        ["src/CaeManager.Application/Comercial/Commands/RegistrarSuscripcionTenant/RegistrarSuscripcionTenantCommand.cs"] =
            new(1, CategoriaUso.ReglaComercial,
                ":69 rechaza suscribir al tenant de plataforma. D-4: SE CONSERVA — es el invariante que " +
                "impide que el tenant #1 salga de SinSuscripcion, y sin él la retirada de la exención sí " +
                "tendría delta de comportamiento"),
        ["src/CaeManager.Application/Inbound/Comercial/Commands/ContratarLineaInbound/ContratarLineaInboundCommand.cs"] =
            new(2, CategoriaUso.ReglaComercial,
                ":139 (proyección) y :146 (predicado) rechazan contratar la línea Inbound al Tenant de plataforma (B-04a), " +
                "como RegistrarSuscripcionTenant rechaza suscribirlo: no concede nada. Defensa en profundidad, porque " +
                "ReglaTenantObjetivoAjeno ya impide abrir la Sesión Privilegiada de Aprovisionamiento sobre la casa propia"),
        ["src/CaeManager.Application/Comercial/Queries/ObtenerEstadoComercialTenants/ObtenerEstadoComercialTenantsQuery.cs"] =
            new(1, CategoriaUso.ReglaComercial,
                ":53 filtro de presentación; la autorización real está tres líneas antes, en " +
                "PuedeGlobalmenteAsync. Se conserva"),
        ["src/CaeManager.Application/Cumplimiento/Commands/RegistrarInstruccionTratamientoIaTenantPropietario/RegistrarInstruccionTratamientoIaTenantPropietarioCommand.cs"] =
            new(1, CategoriaUso.ReglaComercial,
                ":75 rechaza registrar la instrucción de tratamiento IA (REC-035) contra el tenant de " +
                "plataforma — mismo criterio que RegistrarSuscripcionTenantCommand:69: TALVEG no se " +
                "instruye tratamiento a sí misma. La autorización real es PuedeSobreTenantAsync, dos " +
                "líneas antes"),
        ["src/CaeManager.Application/Cumplimiento/Subencargados/AutorizacionSubencargados.cs"] =
            new(1, CategoriaUso.Guarda,
                "rechaza la objeción a un subencargado (#2010, D-7) desde el Tenant de Plataforma: solo objeta el " +
                "Administrador de un Tenant propietario. Impide, no concede: la autoridad la da " +
                "AutoridadSobreAceptacionContractual.EsAdministradorDelTenantPropietarioAsync"),
        ["src/CaeManager.Infrastructure/Persistence/Repositories/SubencargadoRepository.cs"] =
            new(1, CategoriaUso.Guarda,
                "excluye el Tenant de Plataforma de los Tenants propietarios a los que se avisa y cuyo aviso " +
                "exige la activación de un subencargado (#2010, D-7); no concede nada"),
        ["src/CaeManager.Application/Comercial/Common/TenantComercialExtensions.cs"] =
            new(1, CategoriaUso.ReglaComercial,
                ":15 define EsSuscribible = !EsPlataforma. Nuevo en la corrección de hallazgo Codex del " +
                "2026-09-11: ActualizarEstadoComercialTenantCommand (resincronización manual) y el webhook " +
                "de Stripe ahora excluyen al tenant de plataforma con el mismo criterio que " +
                "RegistrarSuscripcionTenantCommand:69, pero ninguno de los dos aparece en esta lista — " +
                "ambos llaman a EsSuscribible() y no mencionan EsPlataforma en su propio fichero. Este es " +
                "el único punto de verdad, y existe en Application (no en CaeManager.Web) precisamente " +
                "porque El_ensamblado_de_Web_no_depende_de_EsPlataforma congela esa frontera a cero"),

        // ── GUARDA ────────────────────────────────────────────────────────────────
        // D-6 b, R-3 (2026-11-20): exclusión de plano del Soporte TALVEG en la vista unificada de Comunicaciones (§ 4.2).
        // Solo impide: con Tenant de origen de plataforma la vista lanza; no concede nada a nadie.
        // R-4 (2026-11-20): la guarda se mueve, sin cambiar, a la entrada que comparten la lista y el selector.
        ["src/CaeManager.Application/Comunicaciones/VistaUnificada/EntradaVistaUnificada.cs"] =
            new(1, CategoriaUso.Guarda,
                "Rechaza la vista unificada de Comunicaciones si el Tenant de origen es de plataforma (Soporte TALVEG, " +
                "§ 4.2 del diseño D-6 b); mitad negativa, no autoriza"),
        ["src/CaeManager.Application/Tenants/OperadorCaeExternoElegible.cs"] =
            new(2, CategoriaUso.Guarda,
                ":28 excluye el Tenant de plataforma de los Operadores CAE externos que el Administrador de un " +
                "Tenant propietario puede autorizar (CrearDelegacionTenantCommand y la consulta del candidato " +
                "del incremento 1b): TALVEG no es Operador CAE por defecto (ADR-011 § 1). No concede capacidad " +
                "a nadie — es la mitad negativa de un fallo cerrado, junto a la guarda de la capacidad " +
                "PuedeActuarComoOperadorCaeExterno (P11). Un comentario más (+1, al fusionar origin/main): " +
                "documenta el criterio interino por perfil que P11 retiró, citando el nombre del identificador " +
                "entre paréntesis — mismo tratamiento que Tenant.cs, que también sube por comentario al " +
                "documentar el criterio sustituido"),
        ["src/CaeManager.Application/Tenants/Queries/AutorizarOperadorCaeExterno/AutorizarOperadorCaeExternoQueries.cs"] =
            new(3, CategoriaUso.Guarda,
                "dos comentarios y :EsPlataforma real, proyectado sobre el Tenant de origen antes de devolverlo " +
                "como autorizante. Hallazgo de Codex (alto) sobre el propio incremento 1b: la consulta pregunta " +
                "la autoridad de forma REFLEXIVA, contra el propio Tenant de origen de quien pregunta — si ese " +
                "Tenant es el de plataforma, PuedeGestionarDelegacionesAsync pasa por la coincidencia trivial " +
                "TenantId == tenantClienteDeleganteId, sin que EsPlataforma entrara en juego. Se corta aquí, " +
                "DESPUÉS de la autoridad (el catálogo no se toca si no hay autoridad, ver el test " +
                "Sin_autoridad_la_busqueda_no_lee_el_catalogo_de_tenants). TALVEG nunca es Tenant propietario " +
                "de un Operador CAE externo (ADR-011 § 1) — es la mitad negativa de un fallo cerrado, defensa " +
                "en profundidad junto a CrearDelegacionTenantCommand.cs"),
        ["src/CaeManager.Application/Tenants/Commands/CrearDelegacionTenant/CrearDelegacionTenantCommand.cs"] =
            new(1, CategoriaUso.Guarda,
                "rechaza como Cliente Delegante al Tenant de plataforma, junto a la comprobación de existencia. " +
                "Mismo hallazgo de Codex que AutorizarOperadorCaeExternoQueries.cs: este comando es quien " +
                "escribe de verdad y no debe depender solo de que la consulta se comporte bien. TALVEG nunca " +
                "es Tenant propietario de un Operador CAE externo (ADR-011 § 1) — mitad negativa de un fallo " +
                "cerrado"),
        ["src/CaeManager.Application/Tenants/Commands/ReactivarDelegacionTenant/ReactivarDelegacionTenantCommand.cs"] =
            new(1, CategoriaUso.Guarda,
                "un :EsPlataforma real en PuedeReactivarAsync, proyectado sobre el Tenant propietario " +
                "(TenantClienteId) de la delegación. Nació en la ronda 2 de Codex sobre el delta del " +
                "incremento 1b (commit 2830297e); desde la decisión SEG-7 del 2026-10-31 la autoridad es " +
                "AdministradorQueReactiva, que no excluye por sí sola el Tenant de plataforma como Tenant " +
                "propietario, así que el Administrador inicial de TALVEG podría reactivar una " +
                "DelegacionTenant heredada sobre TALVEG sin este corte. El comentario que " +
                "lo explica ya no nombra el campo, por eso el recuento es 1. Se corta DESPUÉS de la autoridad " +
                "(mismo orden que el resto de la cadena). TALVEG nunca es Tenant propietario de un Operador CAE " +
                "externo (ADR-011 § 1) — mitad negativa de un fallo cerrado, defensa en profundidad junto a " +
                "CrearDelegacionTenantCommand.cs y AutorizarOperadorCaeExternoQueries.cs"),
        ["src/CaeManager.Application/Tenants/EstadoDeAccesoDelegado.cs"] =
            new(1, CategoriaUso.Guarda,
                "el mismo corte que ReactivarDelegacionTenantCommand.cs, leído en la consulta por lotes " +
                "PermisosAccesosDelegadosQuery: un :EsPlataforma real proyectado sobre el Tenant propietario " +
                "de cada acceso delegado, en el Tenant activo y bajo RLS como la lectura individual, para que " +
                "la pantalla de Delegaciones no ofrezca reactivar una DelegacionTenant heredada sobre TALVEG. " +
                "Solo resta permisos (PermiteReactivar exige además la autoridad de AdministradorQueReactiva); " +
                "no concede nada. TALVEG nunca es Tenant propietario de un Operador CAE externo (ADR-011 § 1)"),
        ["src/CaeManager.Application/Tenants/Commands/CrearAsignacionOperadorDelegado/CrearAsignacionOperadorDelegadoCommand.cs"] =
            new(1, CategoriaUso.Guarda,
                ":EsPlataforma real, proyectado sobre delegacion.TenantClienteId antes de autorizar la asignación " +
                "de un Operador Delegado. Cuarto sitio del mismo hallazgo (barrido pedido por el Orquestador " +
                "Gen2 tras la tercera aparición): PuedeGestionarDelegacionesAsync no excluye por sí sola el " +
                "Tenant de plataforma, así que una DelegacionTenant heredada con el Tenant de plataforma como " +
                "Cliente Delegante podía recibir Operadores Delegados nuevos. Se corta DESPUÉS de la autoridad. " +
                "TALVEG nunca es Tenant propietario de un Operador CAE externo (ADR-011 § 1) — mitad negativa " +
                "de un fallo cerrado, defensa en profundidad junto a los otros tres sitios"),
        ["src/CaeManager.Application/Tenants/Commands/CrearTenantPropietarioDeOperadorCaeExterno/CrearTenantPropietarioDeOperadorCaeExternoCommand.cs"] =
            new(2, CategoriaUso.Guarda,
                "la proyección del Operador y el rechazo de un Operador que sea el Tenant de plataforma: " +
                "TALVEG no es Operador CAE por defecto (ADR-011 § 1). No concede capacidad a nadie — es la " +
                "mitad negativa de un fallo cerrado, y va además de la guarda de la capacidad concedida " +
                "PuedeActuarComoOperadorCaeExterno (el test de integración concede la capacidad a la " +
                "plataforma con HabilitarComoOperadorCaeExterno(), no cambia su perfil, para que solo esta " +
                "guarda EsPlataforma lo rechace — actualizado en P11, 2026-09-23, ver Tenant.cs)"),
        ["src/CaeManager.Application/Tenants/Queries/ObtenerOperadoresCaeExternos/ObtenerOperadoresCaeExternosQuery.cs"] =
            new(1, CategoriaUso.Guarda,
                "excluye el Tenant de plataforma del listado de Operadores CAE externos. Solo recorta un " +
                "listado ya autorizado por PuedeGlobalmenteAsync; no concede nada"),
        ["src/CaeManager.Infrastructure/Exportacion/ExportacionCompletaTenant.cs"] =
            new(4, CategoriaUso.Guarda,
                "lee el flag del Tenant pedido y rechaza exportar el Tenant de plataforma TALVEG como si fuera un " +
                "Tenant propietario, en las dos vías: la de la CLI (autorizada por la concesión AdminPlataforma " +
                "vigente sobre ese Tenant) y la del autoservicio (#2008, autorizada por AutoridadExportacionCompleta " +
                "al solicitar). Solo impide; no concede nada"),
        ["src/CaeManager.Application/Exportacion/AutoridadExportacionCompleta.cs"] =
            new(1, CategoriaUso.Guarda,
                "la exportación completa en autoservicio (#2008, D-8) se rechaza en el Tenant de plataforma TALVEG, " +
                "que no es un Tenant propietario de datos de cliente. Va después de exigir rol efectivo Administrador " +
                "sin contexto cruzado y Administrador en la base: solo impide, no concede"),
        ["src/CaeManager.Infrastructure/Exportacion/GeneradorExportacionCompletaHostedService.cs"] =
            new(1, CategoriaUso.Guarda,
                "el servicio de fondo de la exportación en autoservicio (#2008) solo recorre los Tenants que no son " +
                "el de plataforma: recorta el conjunto sobre el que trabaja, no concede nada a nadie"),
        ["src/CaeManager.Infrastructure/VigilanciaNormativa/VigilanciaNormativaBoeHostedService.cs"] =
            new(1, CategoriaUso.DestinoDeEscritura,
                "busca el Tenant de plataforma para guardar en su ámbito los avisos globales del BOE y su registro de " +
                "auditoría; exige que haya uno solo. No concede nada"),
        ["src/CaeManager.Infrastructure/MultiTenancy/RetiradaTenantDemoService.cs"] =
            new(2, CategoriaUso.Guarda,
                ":139 rechaza retirar el tenant de plataforma, :55 lo documenta. No concede capacidad a " +
                "nadie: es la mitad negativa de un fallo cerrado, y el servicio ya lleva una segunda barrera " +
                "independiente (allowlist de nombres de demo). Entró en d4114d22 (#312), DESPUÉS de que el " +
                "informe de readiness levantara su inventario — es el consumidor que justifica este ratchet"),

        ["src/CaeManager.Infrastructure/Autorizacion/VistaDemoActual.cs"] =
            new(1, CategoriaUso.Guarda,
                ":231 excluye al tenant de plataforma del conjunto de tenants de demo donde puede actuar " +
                "la lente del selector de vista de demo. No concede capacidad a nadie —la lente solo " +
                "estrecha— y es la mitad negativa de un fallo cerrado, con la allowlist exacta de nombres " +
                "de RetiradaTenantDemoService como segunda barrera independiente: un tenant de plataforma " +
                "bautizado por casualidad como uno de demo nunca activa la lente"),

        // ── BOOTSTRAP ─────────────────────────────────────────────────────────────
        ["src/CaeManager.Infrastructure/Persistence/Configurations/TenantConfiguration.cs"] =
            new(3, CategoriaUso.Bootstrap,
                ":63 HasData — única vía de producción que fija el flag; :61 y :71 lo documentan"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/DelegacionesSoporteSeeder.cs"] =
            new(2, CategoriaUso.Bootstrap,
                ":31 localiza el tenant de plataforma, :42 decide a quién aprovisionar. Los retira B: el " +
                "seeder se elimina, porque ConcesionesSoloPorActoExplicitoTests ya nombra su " +
                "pre-aprovisionamiento como el antipatrón a no repetir en el plano 3"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/LineaOutboundGestionPropiaDemoSeeder.cs"] =
            new(2, CategoriaUso.Bootstrap,
                "la guarda de gestión propia de la siembra de la línea P de Development: la proyección del Tenant de su lista " +
                "cerrada lee EsPlataforma y la decisión lo usa para OMITIR el Tenant (fallo cerrado: un Tenant de plataforma no " +
                "recibe la línea). No concede capacidad a nadie ni lo lee ninguna ruta de la aplicación; solo con " +
                "DatosPrueba:Activo y en Development"),

        // ── PORTADOR ──────────────────────────────────────────────────────────────
        ["src/CaeManager.Domain/Tenants/Tenant.cs"] =
            new(8, CategoriaUso.Portador,
                ":35 propiedad, :107 asignación en el ctor, :113 comentario y :124 MarcarComoPlataforma, que " +
                "aporta DOS apariciones porque el nombre del método y el del campo casan ambos (5, el " +
                "PORTADOR original). Eran 7 hasta A4.2: DejarDeSerPlataforma se retiró por código muerto —una " +
                "sola aparición en todo el repo, su propia definición— y el ratchet se puso rojo con «= 5 (la " +
                "lista dice 7)» hasta actualizar este número. Ésa es la razón de que la comparación sea de " +
                "igualdad y no de umbral. P11 (2026-09-23) añade 3 más, las tres solo comentario: :53 y :56 " +
                "en el nuevo campo PuedeActuarComoOperadorCaeExterno (documenta el criterio interino que " +
                "sustituye, que mencionaba EsPlataforma, y su analogía con EsPlataforma) y :128 en su " +
                "mutador HabilitarComoOperadorCaeExterno (mismo criterio que MarcarComoPlataforma). Total 8"),

        // ── COMENTARIO ────────────────────────────────────────────────────────────
        ["src/CaeManager.Application/Plataforma/IAutorizacionAdminPlataforma.cs"] =
            new(1, CategoriaUso.Comentario, ":10 — documenta que la capacidad NO consulta el flag"),
        ["src/CaeManager.Application/Plataforma/IRaizBootstrapPlataforma.cs"] =
            new(2, CategoriaUso.Comentario, ":8 y :19 — documentan que dejó de ser autoridad transversal"),
        ["src/CaeManager.Application/Plataforma/Commands/AutoConcederPrivilegio/AutoConcederPrivilegioCommand.cs"] =
            new(2, CategoriaUso.Comentario, ":123 y :126 — la superficie que le queda como autoridad"),
        ["src/CaeManager.Application/Plataforma/Queries/PuedeInicializarPlataforma/PuedeInicializarPlataformaQuery.cs"] =
            new(1, CategoriaUso.Comentario, ":27 — advierte contra comparar aquí contra el flag"),
        ["src/CaeManager.Application/Tenants/IAutorizacionDelegacionTenant.cs"] =
            new(1, CategoriaUso.Comentario, ":18 — documenta por qué esta autorización NO lo consulta"),
        ["src/CaeManager.Application/Tenants/Queries/EsAdministradorPlataforma/EsAdministradorPlataformaQuery.cs"] =
            new(1, CategoriaUso.Comentario, ":21 — declara la dependencia como transitoria"),
        ["src/CaeManager.Application/Tenants/Queries/EsTenantOrigenPlataforma/EsTenantOrigenPlataformaQuery.cs"] =
            new(1, CategoriaUso.Comentario,
                ":8 — el código real no menciona el flag (llama a AutorizacionAccesoSoporte por nombre de " +
                "método, no por Tenant.EsPlataforma); documenta de dónde sale la mitad del criterio que expone"),
        ["src/CaeManager.Infrastructure/DependencyInjection/InfrastructureServiceCollectionExtensions.cs"] =
            new(1, CategoriaUso.Comentario, ":440 — documenta que NO se consulta a propósito"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/DelegacionDemoSeeder.cs"] =
            new(1, CategoriaUso.Comentario, ":20"),

        // ── MIGRACIÓN MANUAL ──────────────────────────────────────────────────────
        // Las migraciones se excluyen por SUFIJO de nombre generado, no por carpeta. Es
        // deliberado: excluir la carpeta entera —lo cómodo— dejaría un agujero por el que
        // se puede conceder autoridad en SQL crudo sin que nada lo vea.
        // P1-M3: la línea base compactada sustituye a las cuatro migraciones que estaban
        // aquí (LineaBase, AgregarCapacidadOperadorCaeExternoATenant,
        // RestablecimientoSegundoFactorPorSoporte y SerializarAdministradorUnicoEnRestablecimiento).
        // Su esquema es el volcado del que dejaban: la columna, y la función de
        // restablecimiento de 2FA en su versión final (comentario y predicado, que solo
        // restringen). El backfill de AgregarCapacidadOperadorCaeExternoATenant no corre
        // sobre una base nueva y desaparece con la compactación.
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20261109190000_PlataformaAjustaSegundoFactorTenant.cs"] =
            new(3, CategoriaUso.MigracionManual,
                "comentario y predicados de app_cambiar_segundo_factor_tenant_por_plataforma (decisiones del " +
                "2026-11-08; ADR-011 § 8.7.3): el actor debe pertenecer a un Tenant de plataforma y el Tenant objetivo no " +
                "serlo. Solo restringe, no concede."),
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20261030220000_PlataformaConcedeAdministrador.cs"] =
            new(3, CategoriaUso.MigracionManual,
                "doc-comment, comentario y predicados de app_conceder_administrador_por_plataforma (decisión del " +
                "2026-10-30; ADR-011 § 8.7.3): el actor debe pertenecer a un Tenant de plataforma y el Tenant objetivo no " +
                "serlo. Solo restringe, no concede."),
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20261101010000_ActorPlataformaExportaTenant.cs"] =
            new(2, CategoriaUso.MigracionManual,
                "doc-comment y predicado de app_actor_plataforma_que_exporta (M-36, decisión de Chris del 2026-10-31): " +
                "la cuenta que pide --exportar-tenant debe ser de un Tenant de plataforma, además de la concesión " +
                "AdminPlataforma que alcanza el Tenant. Solo restringe, no concede."),
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20261101180000_OraculosTransversalesExigenContextoFirmado.cs"] =
            new(2, CategoriaUso.MigracionManual,
                "el mismo predicado de app_actor_plataforma_que_exporta en el Up y en el Down: la función se reescribe " +
                "para exigir el contexto firmado y no cambia qué cuenta admite. Solo restringe, no concede."),
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20261026120000_SoporteRevocaOperadorCaeExterno.cs"] =
            new(3, CategoriaUso.MigracionManual,
                "doc-comment, comentario y predicado de app_revocar_operador_cae_externo_por_soporte (enmienda de " +
                "ADR-004 § 12.2 del 2026-10-26; ADR-011 § 8.7.3): el actor de la Sesión Privilegiada debe pertenecer a un Tenant de plataforma. Solo restringe, como el segundo factor"),
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20261114120000_SoporteRevocaOperacionesOutboundAcotadas.cs"] =
            new(3, CategoriaUso.MigracionManual,
                "comentario y predicado de app_revocar_operador_cae_externo_por_soporte en el Up y el mismo predicado en " +
                "el Down (cuerpo de 20261026120000): la función se reescribe para cerrar también las Asignaciones de " +
                "Operación Outbound acotadas (decisión de Chris del 2026-11-14) y no cambia qué cuenta admite. Solo restringe"),
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20261116040000_AnadeProcedenciaDeOperacionExterna.cs"] =
            new(2, CategoriaUso.MigracionManual,
                "el mismo predicado de app_revocar_operador_cae_externo_por_soporte (cuerpo de 20261114120000) en el Up y " +
                "en el Down: la función se reescribe solo para bloquear sus operaciones con FOR NO KEY UPDATE en vez de " +
                "FOR UPDATE (interbloqueo con el Encargo de Administración, ronda 4 de Codex en la PR #2237) y no cambia " +
                "qué cuenta admite. Solo restringe"),
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20261117170000_SoloElAdministradorLeeLaActividadDeSoporte.cs"] =
            new(1, CategoriaUso.MigracionManual,
                "política PERMISSIVE de SELECT plataforma_lee_su_visita (RegistrosActividadSoporte, solo cae_app_runtime): " +
                "la rama esLaPlataforma de ObtenerActividadSoporteQuery en SQL, para que la barrera de rol del " +
                "Administrador no le quite a Soporte TALVEG la traza de su propia visita. Solo dentro del Tenant del " +
                "contexto, así que no ve nada que aislamiento_tenant no dejara ver antes"),
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20261205184143_AnadeVinculoContratoPorCifInbound.cs"] =
            new(1, CategoriaUso.MigracionManual,
                "predicado NOT t.\"EsPlataforma\" de la regla auxiliar app_inbound_tenant_tec_elegible, que usan el vínculo por " +
                "CIF (DN-1 (b)) y el predicado del atajo (DN-1 (a)): el mismo criterio que el cotejo de CIF, un Tenant de " +
                "plataforma nunca es el Tenant TEC de un contrato. Solo excluye; no concede nada a ninguna cuenta"),
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20261202202323_AnadeCotejoCifInbound.cs"] =
            new(1, CategoriaUso.MigracionManual,
                "predicado NOT t.\"EsPlataforma\" de app_inbound_empresa_por_cif (B-07, cotejo de CIF del alta de una " +
                "Empresa contratista): un Tenant de plataforma nunca cuenta como Tenant TEC coincidente, así que su " +
                "razón social no se revela por CIF. Solo excluye; no concede nada a ninguna cuenta"),
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20261027073902_AnadeContactosSeguridadTenant.cs"] =
            new(2, CategoriaUso.MigracionManual,
                "comentario y predicado de app_resolver_contacto_seguridad (aviso de violaciones de seguridad, " +
                "incremento 3a): quien valida o rechaza debe ser una cuenta de un Tenant de plataforma trabajando desde " +
                "ese Tenant, además de la concesión AdminPlataforma global. Solo restringe, como el segundo factor"),
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20261101163000_AnadeEnviosAvisoIncidenteSeguridad.cs"] =
            new(2, CategoriaUso.MigracionManual,
                "comentario y predicado de app_actor_plataforma_aviso_seguridad (aviso de violaciones de seguridad, " +
                "incremento 3b): quien decide sobre un incidente o envía su aviso debe ser una cuenta de un Tenant de " +
                "plataforma trabajando desde ese Tenant, además de la concesión AdminPlataforma global. Solo restringe"),
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20261028070101_ContactoSeguridadCuatroOjos.cs"] =
            new(4, CategoriaUso.MigracionManual,
                "comentario y predicado de app_resolver_contacto_seguridad en Up (cuerpo nuevo con los cuatro ojos) y en " +
                "Down (cuerpo de 20261027073902), los mismos que allí: quien resuelve debe ser una cuenta de un Tenant de " +
                "plataforma trabajando desde ese Tenant. Solo restringe"),
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20260926160042_LineaBaseCompactada.Esquema.cs"] =
            new(3, CategoriaUso.MigracionManual,
                ":217 comentario y :221 predicado de app_restablecer_segundo_factor_por_soporte (ADR-011 § 8.7.3, " +
                "solo restringe), :1886 DDL de la columna"),
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20260926160042_LineaBaseCompactada.cs"] =
            new(1, CategoriaUso.MigracionManual, ":160 columnas de la fila sembrada del Tenant por defecto"),
    };

    // ══════════════════════════════════════════════════════════════════════════════
    // INSTRUMENTO 1 — barrido de fuente por identificador
    // ══════════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Los_usos_de_EsPlataforma_en_el_codigo_fuente_son_exactamente_los_congelados()
    {
        var (conteos, _) = EscanearFuente();

        var esperado = Autorizados.ToDictionary(e => e.Key, e => e.Value.Apariciones);

        var sobrantes = conteos
            .Where(c => !esperado.TryGetValue(c.Key, out var n) || n != c.Value)
            .Select(c => $"{c.Key} = {c.Value}" +
                         (esperado.TryGetValue(c.Key, out var n) ? $" (la lista dice {n})" : " (RUTA NUEVA)"))
            .OrderBy(x => x);

        var faltantes = esperado
            .Where(e => !conteos.ContainsKey(e.Key))
            .Select(e => $"{e.Key} = {e.Value} (LA LISTA LO AFIRMA, EL ÁRBOL NO LO TIENE)")
            .OrderBy(x => x);

        string.Join(Environment.NewLine, sobrantes.Concat(faltantes)).Should().BeEmpty(
            "el conjunto de sitios que dependen de Tenant.EsPlataforma está congelado por A4 (decisión D-1). " +
            "Una ruta nueva es un consumidor sin clasificar: dale categoría y motivo en Autorizados, en este " +
            "mismo commit, o no entra. Un conteo distinto en una ruta conocida es una lectura añadida o " +
            "retirada dentro de un fichero ya autorizado — si la retiró B o C, actualiza el número aquí; si " +
            "la añadió alguien, justifícala. Y un conteo que la lista afirma pero el árbol no tiene es una " +
            "entrada muerta: la lista estaría declarando una revisión que ya no corresponde al código");
    }

    /// <summary>
    /// Guarda anti-vacío. Corre <b>el mismo</b> escaneo que vigila el test de arriba — no
    /// una reimplementación —, porque el primer modo de fallo de la auditoría del
    /// 2026-08-23 fue exactamente ése: una guarda que sumaba su propia lista y dejaba el
    /// ratchet inerte con los dos tests en verde.
    /// </summary>
    [Fact]
    public void El_escaneo_de_fuente_mira_donde_dice_mirar()
    {
        var (conteos, universo) = EscanearFuente();

        conteos.Should().NotBeEmpty("un escaneo que no encuentra nada no está vigilando nada");

        universo.Count.Should().BeGreaterThan(1200,
            "el árbol tenía ~1570 ficheros con extensión vigilada bajo src/ el 2026-08-29; un universo muy " +
            "por debajo significa que el barrido dejó de recorrer lo que cree recorrer");

        universo.Should().Contain(r => r.EndsWith(".razor", StringComparison.OrdinalIgnoreCase),
            "un bloque @code es C#: si los .razor se caen del barrido, la mitad de la UI deja de estar vigilada");

        universo.Should().Contain(r => r.StartsWith("src/CaeManager.Web/", StringComparison.Ordinal),
            "CaeManager.Web entra en el barrido; dejarlo fuera fue el tercer modo de fallo de la auditoría");

        conteos.Should().ContainKey("src/CaeManager.Domain/Tenants/Tenant.cs",
            "centinela: si el escaneo deja de ver el fichero que DEFINE la propiedad, todo lo demás es aire");
    }

    /// <summary>
    /// La exclusión por sufijo de fichero generado tiene que estar excluyendo algo. Una
    /// exclusión que no excluye nada es una condición muerta que nadie volvería a mirar.
    /// </summary>
    [Fact]
    public void La_exclusion_de_ficheros_generados_sigue_excluyendo_algo()
    {
        var raiz = RaizDelRepositorio();
        var src = Path.Combine(raiz, "src");

        var generados = Directory
            .EnumerateFiles(src, "*", SearchOption.AllDirectories)
            .Where(NoEstaEnBinNiObj)
            .Count(EsGenerado);

        generados.Should().BeGreaterThanOrEqualTo(2,
            "había 113 snapshots EF el 2026-08-29 y, tras la compactación de migraciones (P1-M3), quedan el " +
            ".Designer.cs de la línea base y el ModelSnapshot, que nombran EsPlataforma; si esto baja a cero, el " +
            "filtro por sufijo dejó de casar y sus falsos positivos entrarían en el conteo");
    }

    // ══════════════════════════════════════════════════════════════════════════════
    // INSTRUMENTO 2 — barrido del ensamblado compilado
    // ══════════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// El barrido de fuente tiene un punto ciego: el literal partido
    /// (<c>"EsPlat" + "aforma"</c>, que Roslyn pliega en compilación) y la dependencia
    /// cableada sin nombrar el identificador. Ambos dejan el nombre en el heap
    /// <c>#Strings</c> del ensamblado, así que se ven aquí y no allí.
    ///
    /// <para>
    /// <c>CaeManager.Web</c> tiene <b>cero</b> apariciones en fuente, y esa es la
    /// afirmación que esta línea protege de un plumazo para los 164 <c>.razor</c> y sus
    /// code-behind, sin depender de que el barrido de texto acierte con el formato.
    /// </para>
    /// </summary>
    [Fact]
    public void El_ensamblado_de_Web_no_depende_de_EsPlataforma()
    {
        ContieneLaSecuencia(BytesDelEnsamblado("CaeManager.Web.dll"), "EsPlataforma")
            .Should().BeFalse(
                "CaeManager.Web no consulta el flag por ninguna vía. Si esto se pone rojo, alguien introdujo " +
                "una dependencia en la capa web —posiblemente en un .razor, posiblemente con el identificador " +
                "partido o cableado— y hay que clasificarla antes de aceptarla");
    }

    /// <summary>
    /// Prueba de vida del instrumento 2. Sin ella, un barrido que no encontrase la
    /// secuencia en <i>ningún</i> ensamblado pasaría el test de arriba por vacuidad —
    /// que es el falso negativo perfecto.
    /// </summary>
    [Fact]
    public void El_barrido_de_ensamblados_sabe_encontrar_la_secuencia()
    {
        ContieneLaSecuencia(BytesDelEnsamblado("CaeManager.Domain.dll"), "EsPlataforma")
            .Should().BeTrue(
                "CaeManager.Domain DEFINE la propiedad, así que su nombre está en el heap de cadenas. Si esto " +
                "falla, el instrumento no sabe leer ensamblados y su compañero verde no significa nada");

        ContieneLaSecuencia(BytesDelEnsamblado("CaeManager.Domain.dll"), "EstaSecuenciaNoExisteEnNingunEnsamblado")
            .Should().BeFalse(
                "control negativo: si el buscador dijera que sí a cualquier cosa, el control positivo de " +
                "arriba también saldría verde y ninguno de los dos significaría nada");
    }

    // ══════════════════════════════════════════════════════════════════════════════
    // INSTRUMENTO 3 — reflexión sobre la superficie pública de Tenant
    // ══════════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Se compara el <b>conjunto completo</b> de miembros públicos declarados, no la
    /// ausencia de un nombre concreto. Vigilar un nombre exacto fue el cuarto modo de
    /// fallo de la auditoría: se esquiva renombrando, sin tocar el ratchet.
    /// </summary>
    [Fact]
    public void La_superficie_publica_de_Tenant_no_gana_mutadores_del_flag()
    {
        var miembros = typeof(Tenant)
            .GetMembers(System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.Static
                        | System.Reflection.BindingFlags.DeclaredOnly)
            .Where(m => m.MemberType is System.Reflection.MemberTypes.Method
                                     or System.Reflection.MemberTypes.Property)
            .Select(m => m.Name)
            .Where(n => !n.StartsWith("get_", StringComparison.Ordinal)
                        && !n.StartsWith("set_", StringComparison.Ordinal))
            .Distinct()
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        miembros.Should().BeEquivalentTo(SuperficiePublicaDeTenant,
            "cualquier método público nuevo en Tenant puede ser un mutador del flag con otro nombre. Si el " +
            "miembro es legítimo, añádelo a SuperficiePublicaDeTenant en el mismo commit; si retiras " +
            "DejarDeSerPlataforma (A4.2), quítalo de aquí y baja el conteo de Tenant.cs de 7 a 5");
    }

    [Fact]
    public void EsPlataforma_conserva_su_forma_y_no_tiene_setter_publico()
    {
        var propiedad = typeof(Tenant).GetProperty(nameof(Tenant.EsPlataforma));

        propiedad.Should().NotBeNull("es el portador que este ratchet vigila");
        propiedad!.PropertyType.Should().Be(typeof(bool));
        propiedad.GetSetMethod(nonPublic: false).Should().BeNull(
            "un setter público convertiría el flag en algo que cualquiera puede cambiar desde fuera del dominio");
    }

    /// <summary>
    /// Evita el "DTO portador": un tipo de Application o de Web que reexporte el flag y
    /// lo convierta en autoridad de facto sin que el nombre aparezca en un predicado.
    /// </summary>
    [Fact]
    public void Ningun_tipo_publico_de_Application_ni_de_Web_reexporta_el_flag()
    {
        var ensamblados = new[]
        {
            typeof(CaeManager.Application.Common.AmbitoTenantExplicito).Assembly,
            typeof(CaeManager.Web.Services.CabecerasSeguridadExtensions).Assembly,
        };

        var reexportadores = ensamblados
            .SelectMany(a => a.GetExportedTypes())
            .SelectMany(t => t.GetMembers(System.Reflection.BindingFlags.Public
                                          | System.Reflection.BindingFlags.Instance
                                          | System.Reflection.BindingFlags.Static
                                          | System.Reflection.BindingFlags.DeclaredOnly)
                .Where(m => m.Name == "EsPlataforma")
                .Select(m => $"{t.FullName}.{m.Name}"))
            .Distinct()
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        string.Join(Environment.NewLine, reexportadores).Should().BeEmpty(
            "reexportar el flag en un DTO lo convierte en autoridad de facto en una capa que este ratchet " +
            "vigila por texto, donde el predicado ya no menciona a Tenant");
    }

    /// <summary>
    /// La superficie pública de <see cref="Tenant"/> el 2026-08-29. No es una lista de
    /// prohibidos: es el conjunto entero, para que un mutador nuevo no pueda colarse con
    /// cualquier nombre.
    /// </summary>
    private static readonly string[] SuperficiePublicaDeTenant =
    [
        "ActualizarEstadoComercial",
        // Cortes de las claves de API por estado del Tenant: no tocan el flag.
        "AdmiteClaveEmitidaEn",
        "ClavesApiValidasDesdeUtc",
        // Add-on de subida automática: solo toca su propia columna.
        "AddOnSubidaAutomaticaActivo",
        "CambiarAddOnSubidaAutomatica",
        // Habilitación de la vía de integración: solo toca su propia columna.
        "CambiarIntegracionHabilitada",
        "IntegracionHabilitada",
        "CambiarPerfilVocabulario",
        // Alta autónoma (A1): tipo de Tenant; solo toca su propia columna. El CIF del Tenant propietario
        // vive fuera de Tenant, en CifPropietarioTenant.
        "DeclararTipo",
        "TipoTenant",
        "CreadoEnUtc",
        "DatosDemoCompletadosEnUtc",
        "EsPlataforma",
        // Marcador de Tenant participante TEC (D3): la propiedad y su único mutador, que solo pone ese marcador y solo lo
        // llama MarcarTenantComoParticipanteTecCommand (UnicoEscritorDeEsParticipanteTecTests).
        "EsParticipanteTec",
        "MarcarComoParticipanteTec",
        "Estado",
        "EstadoComercial",
        "EstadoComercialActualizadoEnUtc",
        // Logo del Tenant (selector de Tenant, lote 1): solo tocan las tres columnas del logo.
        "EstablecerLogo",
        "HabilitarComoOperadorCaeExterno",
        "LogoActualizadoEnUtc",
        "LogoArchivoClave",
        "LogoVersion",
        "MarcarComoPlataforma",
        "MarcarDatosDemoCompletados",
        "Nombre",
        "PerfilVocabulario",
        "PuedeActuarComoOperadorCaeExterno",
        "Reactivar",
        "RenombrarA",
        "RestaurarLogo",
        "RetirarLogo",
        "StripeCustomerId",
        "StripeSubscriptionId",
        "Suspender",
        "VincularSuscripcionStripe",
    ];

    // ══════════════════════════════════════════════════════════════════════════════
    // Mecánica compartida
    // ══════════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Único punto de descubrimiento. Devuelve también el universo recorrido para que las
    /// guardas puedan comprobar el alcance sobre <b>este mismo</b> barrido.
    /// </summary>
    private static (Dictionary<string, int> Conteos, List<string> Universo) EscanearFuente()
    {
        var raiz = RaizDelRepositorio();
        var src = Path.Combine(raiz, "src");

        var conteos = new Dictionary<string, int>(StringComparer.Ordinal);
        var universo = new List<string>();

        foreach (var archivo in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            if (!NoEstaEnBinNiObj(archivo)) continue;
            if (!ExtensionesVigiladas.Contains(Path.GetExtension(archivo), StringComparer.OrdinalIgnoreCase))
                continue;

            var relativa = Path.GetRelativePath(raiz, archivo).Replace(Path.DirectorySeparatorChar, '/');
            universo.Add(relativa);

            if (EsGenerado(archivo)) continue;

            var apariciones = Patron.Matches(File.ReadAllText(archivo)).Count;
            if (apariciones > 0) conteos[relativa] = apariciones;
        }

        return (conteos, universo);
    }

    /// <summary>
    /// Los snapshots de EF se excluyen por <b>sufijo de nombre</b>, nunca por carpeta: una
    /// migración escrita a mano que toque el flag tiene que poner esto en rojo.
    /// </summary>
    private static bool EsGenerado(string archivo)
    {
        var nombre = Path.GetFileName(archivo);
        return nombre.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
               || nombre.EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase);
    }

    private static bool NoEstaEnBinNiObj(string archivo) =>
        !archivo.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && !archivo.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    /// <summary>
    /// Búsqueda de <b>subsecuencia contigua</b>, escrita a mano a propósito.
    ///
    /// <para>
    /// La primera versión usaba <c>Should().NotContain(bytes)</c> de FluentAssertions, que
    /// sobre una colección compara <b>elemento a elemento</b>: comprobaba si el ensamblado
    /// contiene los bytes de <c>'E'</c>, <c>'s'</c>, <c>'P'</c>… por separado, cosa que
    /// cumple cualquier binario. El test negativo fallaba siempre y —lo grave— el control
    /// positivo pasaba <b>vacuamente</b>. Es el cuarto modo de fallo de la auditoría del
    /// 2026-08-23 en su forma más pura: el instrumento medía otra cosa que la prometida, y
    /// solo se vio al leer los bytes del mensaje de error.
    /// </para>
    /// </summary>
    private static bool ContieneLaSecuencia(byte[] heno, string aguja)
    {
        var patron = Encoding.UTF8.GetBytes(aguja);
        if (patron.Length == 0 || heno.Length < patron.Length) return false;

        for (var i = 0; i <= heno.Length - patron.Length; i++)
        {
            var j = 0;
            while (j < patron.Length && heno[i + j] == patron[j]) j++;
            if (j == patron.Length) return true;
        }

        return false;
    }

    private static byte[] BytesDelEnsamblado(string nombre)
    {
        var ruta = Path.Combine(AppContext.BaseDirectory, nombre);

        File.Exists(ruta).Should().BeTrue(
            $"un barrido de bytes sobre un fichero ausente es el falso negativo perfecto: {nombre} tiene que " +
            "estar en la salida del test para que su ausencia de la secuencia signifique algo");

        return File.ReadAllBytes(ruta);
    }

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        if (actual is null)
            throw new InvalidOperationException(
                "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory +
                " — este test necesita el árbol fuente del repositorio, no solo los ensamblados compilados.");

        return actual.FullName;
    }
}
