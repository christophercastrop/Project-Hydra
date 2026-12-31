using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <b>Qué ficheros pueden establecer un tenant explícito fuera de sesión, y cuáles no.</b>
///
/// <para>
/// <c>AmbitoTenantExplicito.Establecer(Guid)</c> es un método público que acepta
/// cualquier <c>Guid</c> y cambia el tenant tanto para el filtro global de EF como
/// para RLS (<c>TenantRlsConnectionInterceptor</c> lee <c>TenantIdActual</c> para el
/// <c>SET app.tenant_id</c>). Es <b>autoridad ambiental separada del control de
/// autorización</b>: el método en sí no comprueba nada — confía en que quien lo llama
/// ya decidió, por otra vía, que ese tenant es el correcto. Auditoría del Módulo 1,
/// hallazgo 🟠 #3 (2026-08-30), sin vulnerabilidad demostrada: hoy los 26 sitios que
/// lo llaman pasan un <c>Guid</c> que viene de una fuente ya verificada — una entidad
/// cargada por su Id autorizado, una credencial comprobada, o la propia enumeración
/// interna de un seeder o de un job de fondo — nunca de un parámetro externo sin
/// validar. Este ratchet no cambia esa realidad: la fija, para que un sitio nuevo que
/// pase un Guid sin verificar tenga que declararlo aquí y no colarse en silencio.
/// </para>
///
/// <para>
/// <b>Por qué a nivel de fichero y no de línea.</b> A diferencia de
/// <see cref="UsosDeEsPlataformaCongeladosTests"/> (que cuenta apariciones exactas
/// porque ahí importa el número), aquí la pregunta es binaria por sitio de llamada:
/// ¿qué construye el <c>Guid</c> que se pasa, un dato ya autorizado o algo que no lo
/// está? Eso se lee una vez por fichero al añadir la entrada; contar líneas no
/// aportaría nada que el motivo escrito no diga ya, y con 45 llamadas en 26 ficheros
/// —varios de ellos con 2 o más, como <c>DelegacionDemoSeeder</c> con 10— sí añadiría
/// churn: cualquier <c>using</c> nuevo dentro de un fichero ya categorizado pondría
/// esto en rojo sin que la propiedad vigilada hubiera cambiado.
/// </para>
///
/// <para>
/// <b>Lo que este ratchet NO demuestra.</b> (1) Que el <c>Guid</c> de cada llamada sea
/// correcto en tiempo de ejecución — congela <i>de dónde viene sintácticamente</i>
/// (el nombre de la variable/expresión, leído en la categorización), no que esa
/// variable contenga siempre el tenant debido; eso lo prueban los tests de
/// integración de cada consumidor, no este. (2) Que la categoría asignada sea
/// verificada por el instrumento — es lectura humana, igual que en
/// <see cref="FronteraDeSeedersDeBootstrapTests"/>. (3) Nada sobre <c>tests/</c>, que
/// queda fuera a propósito: un test que abra el ámbito para sembrar datos de prueba
/// no es el patrón de producción que esto vigila.
/// </para>
/// </summary>
public class LlamadasAAmbitoTenantExplicitoCongeladasTests
{
    private enum Categoria
    {
        /// <summary>
        /// El comando/consulta de Application ya cargó y validó una entidad
        /// (Delegación, Cliente) por su Id autorizado antes de establecer el
        /// ámbito con el TenantId que esa entidad trae.
        /// </summary>
        DelegacionOClienteYaValidado,

        /// <summary>
        /// Job de fondo (HostedService) que recorre tenants uno a uno desde su
        /// propia enumeración interna — el TenantId no llega de ninguna petición
        /// externa a ese bucle.
        /// </summary>
        JobDeFondoSobreEnumeracionPropia,

        /// <summary>
        /// El TenantId sale de verificar una credencial externa (clave de API,
        /// firma/clientState de webhook) inmediatamente antes de la llamada.
        /// </summary>
        CredencialVerificadaInmediatamenteAntes,

        /// <summary>Siembra o arranque: solo corre en bootstrap, sin sesión de usuario.</summary>
        BootstrapOSiembra,

        /// <summary>
        /// Servicio de la plataforma con su propia comprobación de autoridad ya
        /// hecha antes de esta línea (allowlist, sesión de soporte ya abierta).
        /// </summary>
        ServicioDePlataformaConGuardaPropia,

        /// <summary>
        /// El TenantId es el objetivo explícito de una operación administrativa
        /// de plataforma, verificada contra el modelo de concesiones de ADR-011
        /// § 4bis (<c>IAutorizacionAdminPlataforma.PuedeSobreTenantAsync</c>, o
        /// <c>PuedeGlobalmenteAsync</c> cuando la operación recorre todos los
        /// Tenants y abre el ámbito de cada uno) —
        /// no una Delegación ni un Cliente cargado, sino la capacidad
        /// AdminPlataforma sobre ESE tenant concreto, comprobada antes de la
        /// línea que abre el ámbito.
        /// </summary>
        AdminPlataformaVerificadoPorConcesion,

        /// <summary>
        /// El TenantId es el tenant de ORIGEN del usuario de la sesión
        /// (<c>ICurrentUserService.ObtenerTenantOrigenIdAsync</c>, que sale del
        /// claim de su cuenta, no de la petición ni del workspace que tenga
        /// abierto). Abrir el ámbito sobre la propia organización no cruza
        /// ninguna frontera: devuelve al usuario a donde RLS ya le deja estar,
        /// para leer allí su rol de sesión y escribir lo que es de su Operador CAE.
        /// </summary>
        TenantDeOrigenDelUsuario,

        /// <summary>
        /// Identificación de una cuenta de Identity antes de que exista sesión
        /// (P1-M1: login, 2FA, recuperación, revalidación de la cookie, alta por
        /// SSO). El TenantId es el Tenant propietario de ESA cuenta, resuelto por
        /// una función SECURITY DEFINER acotada o traído por la propia cuenta, y
        /// solo se abre dentro de <c>AmbitoIdentificacionSinTenant</c> o sobre la
        /// cuenta recién creada: nunca con otro Tenant ya en el contexto.
        /// </summary>
        IdentificacionDeCuentaSinSesion,

        /// <summary>
        /// Resolución de un webhook entrante sin sesión (S-C-5: Microsoft 365, WhatsApp). El TenantId lo
        /// devuelve una función SECURITY DEFINER acotada (<c>app_tenant_de_webhook_graph</c>,
        /// <c>app_tenant_de_webhook_whatsapp</c>) que no devuelve nada más; el ámbito se abre solo para leer,
        /// ya bajo RLS, la suscripción o la línea de ESE Tenant: en Graph se verifica su clientState y su
        /// subscriptionId antes de devolver el TenantId al llamador; en WhatsApp el endpoint ya verificó la
        /// firma X-Hub-Signature-256 del cuerpo. Nunca con otro Tenant ya en el contexto.
        /// </summary>
        IdentificacionWebhookSinSesion,
    }

    private sealed record EntradaBlanca(Categoria Categoria, string Motivo);

    /// <summary>
    /// Medido el 2026-08-31 sobre <c>origin/main</c>: 26 ficheros, 45 llamadas.
    /// Cada entrada se leyó en su sitio — el <c>Guid</c> pasado a <c>Establecer</c> y
    /// de dónde sale — antes de asignarle categoría, no al revés.
    /// Actualizado 2026-09-02 (salud de plataforma, A-06/A-07): <b>26 ficheros, 47
    /// llamadas</b> — <c>IngestaWebhookWhatsAppHostedService.cs</c> pasa de 2 a 4 al
    /// cablear el mismo interruptor de <c>CatalogoAutomatizaciones</c> y el mismo
    /// registro de última ejecución que ya tenía su mellizo M365, siempre sobre el
    /// <c>tenantId</c> de la enumeración propia del job.
    /// Actualizado 2026-09-03 (HO-084-01, REC-084): <b>27 ficheros, 50 llamadas</b> —
    /// nuevo <c>RetencionHostedService.cs</c> (3 llamadas), mismo patrón que
    /// <c>VigilanciaVisitasUrgentesHostedService.cs</c>: barrido diario sobre la
    /// enumeración propia de tenants activos.
    /// Actualizado 2026-09-04 (HO-035-02, REC-035): <b>30 ficheros, 54 llamadas</b> —
    /// tres ficheros nuevos de Application (Registrar/Revocar/ObtenerHistorico
    /// de <c>InstruccionTratamientoIaTenantPropietario</c>, categoría nueva
    /// <see cref="Categoria.AdminPlataformaVerificadoPorConcesion"/>) y una
    /// llamada más en <c>DatosPruebaSeeder.cs</c> (de 1 a 2): siembra la
    /// instrucción de Nivel 0 solo para el tenant #1, mismo patrón
    /// <see cref="Categoria.BootstrapOSiembra"/> que ya tenía.
    ///
    /// <para>
    /// Actualizado 2026-09-22 (solicitud de incorporación a cartera): tres
    /// ficheros nuevos de Application. <c>ContextoOperadorCae.cs</c> (2 llamadas,
    /// categoría nueva <see cref="Categoria.TenantDeOrigenDelUsuario"/>) y
    /// Aceptar/Revocar (1 cada uno, sobre el Tenant propietario de una solicitud
    /// ya cargada por el Operador CAE de origen).
    /// </para>
    ///
    /// <para>
    /// Actualizado 2026-09-28 («Asignar empresas» a un Gestor CAE que ya existe):
    /// <c>AsignarCarteraGestorCaeCommand.cs</c> entra con 1 llamada y
    /// <c>AutoridadSobreCarteraDeGestorCae.cs</c> con 1, cuyo Guid sale del
    /// Tenant de origen del propio usuario o de las listas del catálogo del
    /// Operador CAE, nunca de la petición.
    /// </para>
    ///
    /// <para>
    /// Actualizado 2026-10-09 (fin de un apoyo de cartera, I4): entran
    /// <c>TerminarApoyoCarteraCommands.cs</c> (2 llamadas: el Tenant de origen del
    /// actor y el propietario de la propuesta ya cargada por ese origen),
    /// <c>AvisoDeApoyoDeCartera.cs</c> (1, el Operador CAE de esa misma propuesta) y
    /// <c>ObtenerApoyosDeCarteraQuery.cs</c> (1, el Tenant de origen); y
    /// <c>AutoridadSobreCarteraDeGestorCae.cs</c> pasa de 1 a 2 con
    /// <c>ResolverActorAsync</c>, también sobre el Tenant de origen del usuario.
    /// </para>
    ///
    /// <para>
    /// Actualizado 2026-10-08 (Gestor CAE principal, ADR-011 § 2.7): entran
    /// <c>DesignarGestorCaePrincipalCommand.cs</c> (4 llamadas),
    /// <c>RelevoDePrincipalDeCartera.cs</c> (3) y
    /// <c>ObtenerPersonasConCarteraQuery.cs</c> (1). El Tenant propietario sale
    /// siempre de una cartera viva leída del catálogo y acotada al Operador CAE
    /// de origen; el otro Guid es ese mismo Tenant de origen. De la petición
    /// solo llegan la Asignación de Operación y la persona.
    /// </para>
    ///
    /// <para>
    /// Actualizado 2026-11-14 (opción A en la PR #2223, que supera D-9):
    /// <c>RelevoDePrincipalDeCartera.cs</c> vuelve de 5 a 3. Reactivar una
    /// DelegacionTenant ya no repone Asignaciones de Cartera ni la marca de
    /// principal, así que se retiran <c>RestaurarAlReactivarAsync</c> y sus dos
    /// llamadas (al Tenant del Operador CAE y al Tenant propietario).
    /// </para>
    ///
    /// <para>
    /// Actualizado 2026-09-28 (cartera en el alta de un Gestor CAE):
    /// <c>CrearUsuarioCommand.cs</c> entra con 1 llamada, sobre cada Tenant
    /// beneficiario que el catálogo de incorporación a cartera da por asignable
    /// al Operador CAE de origen — el mismo Guid y la misma escritura que
    /// Aceptar, sin la solicitud delante.
    /// </para>
    ///
    /// <para>
    /// Actualizado 2026-09-23 (P11, marcador de elegibilidad de Operador CAE
    /// externo): <c>DelegacionDemoSeeder.cs</c> pasa de 9 a 10 llamadas — el
    /// reaprovisionamiento de un tenant existente que aún no tenía la
    /// capacidad ahora la concede en su propio guardado (<c>Establecer</c>
    /// sobre el mismo <c>tenantExistente.Id</c> que el alta nueva ya usaba),
    /// mismo patrón <see cref="Categoria.BootstrapOSiembra"/> que ya tenía.
    /// </para>
    ///
    /// <para>
    /// Actualizado 2026-09-25 (P1-M1, RLS en <c>AspNetUsers</c>): la tabla de
    /// cuentas deja de verse sin Tenant en el contexto. Cuatro seeders suben una
    /// llamada o dos (<c>DelegacionDemoSeeder</c> 10→12, <c>DelegacionesSoporteSeeder</c>
    /// 3→4, <c>SegundoTenantSeeder</c> 2→3, <c>EscenariosDireccionDemoSeeder</c> 3→4),
    /// todas para buscar una cuenta en el Tenant que el propio seeder ya
    /// resolvió; y entran <c>AlmacenUsuarios</c> e <c>IdentityEndpointsExtensions</c>
    /// con la categoría nueva <see cref="Categoria.IdentificacionDeCuentaSinSesion"/>.
    /// </para>
    ///
    /// <para>
    /// Actualizado 2026-09-18 (REC-212, auditoría de los 42 usos fuera de
    /// Application frente al patrón de envenenamiento de REC-195): esta
    /// tabla ya congelaba la PROCEDENCIA del <c>Guid</c> de cada sitio, pero
    /// no decía nada sobre si REUTILIZAR la misma instancia de scope/DbContext
    /// para varios tenants sin <c>CreateScope()</c> entre vueltas podía
    /// envenenar algo — la pregunta de REC-195, no la de este ratchet. Medido
    /// uno a uno sobre <c>origin/main</c> <c>0ec6c37b</c>:
    /// </para>
    /// <para>
    /// Actualizado 2026-09-23: <c>ExpiracionAsignacionesHostedService.cs</c> entra en
    /// <see cref="Categoria.JobDeFondoSobreEnumeracionPropia"/> (1 llamada), con un
    /// <c>CreateScope()</c> por Tenant — el recuento de la lista de abajo es el del
    /// 2026-09-18 y no lo incluye.
    /// </para>
    /// <list type="bullet">
    /// <item><description>Los 9 ficheros de <see cref="Categoria.JobDeFondoSobreEnumeracionPropia"/>
    /// llaman <c>ambitoFactory.CreateScope()</c> justo antes de cada <c>Establecer</c>: cada
    /// tenant obtiene su propia instancia, inmune por construcción.</description></item>
    /// <item><description>Los 2 de <see cref="Categoria.ServicioDePlataformaConGuardaPropia"/>,
    /// 2 de los 3 de <see cref="Categoria.CredencialVerificadaInmediatamenteAntes"/>
    /// (<c>ApiKeyAuthenticationHandler</c>, <c>WebhookMicrosoft365Endpoints</c>) y
    /// <c>Program.cs</c> nunca visitan más de un tenant POR SU PROPIA llamada a
    /// <c>Establecer</c> — un circuito Blazor, un proceso CLI, una petición HTTP o, en
    /// <c>Program.cs</c>, el único <c>using</c> que siembra <c>TenantSeedData.IdPorDefecto</c>
    /// (línea aparte de los seeders que invoca después, cada uno con sus propias llamadas ya
    /// contadas por separado) no pueden aportar una "vuelta siguiente" que envenenar.</description></item>
    /// <item><description>Los 5 seeders (<c>AsignacionesOperativasBackfillSeeder</c>,
    /// <c>DatosPruebaSeeder</c>, <c>DelegacionDemoSeeder</c>, <c>DelegacionesSoporteSeeder</c>,
    /// <c>SegundoTenantSeeder</c>) de <see cref="Categoria.BootstrapOSiembra"/> SÍ visitan varios
    /// tenants con la misma instancia de <c>DbContext</c> (sin <c>CreateScope</c> entre ellos:
    /// cada uno recibe el <c>dbContextBootstrap</c> que <c>Program.cs</c> crea una sola vez y pasa
    /// de seeder en seeder), pero ninguno resuelve <c>IAlcanceDatosService</c> ni pasa por
    /// <c>IMediator</c> (comprobado por grep, cero apariciones ejecutables) — la precondición del
    /// mecanismo de REC-195 no se da.</description></item>
    /// <item><description><b>El único candidato real</b>: <c>WebhookWhatsAppEndpoints.cs</c> —
    /// el <c>foreach</c> sobre los fragmentos de un mismo payload de Meta puede resolver
    /// tenants distintos por vuelta, con el mismo <c>eventoRepositorio</c>/<c>unitOfWork</c>
    /// (mismo <c>CaeManagerDbContext</c>) inyectados una sola vez por petición. Reproducido antes
    /// de concluir nada (no solo leído): <c>WebhookLoopSinCreateScopeEntreTenantsTests</c>
    /// (<c>tests/CaeManager.IntegrationTests/MultiTenancy/</c>) confirma con Postgres real que, sin
    /// transacción explícita, cada <c>SaveChangesAsync</c> reabre físicamente la conexión y
    /// <c>TenantRlsConnectionInterceptor</c> refresca <c>app.tenant_id</c> al tenant vigente en
    /// cada vuelta — y su control positivo demuestra que el MISMO instrumento SÍ detecta el
    /// patrón peligroso (conexión mantenida abierta a mano entre vueltas) cuando existe.</description></item>
    /// </list>
    /// </summary>
    private static readonly Dictionary<string, EntradaBlanca> Autorizados = new()
    {
        ["src/CaeManager.Infrastructure/Comunicaciones/ContextoOperativoConversacionService.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "Operador CAE de la Asignación de Operación vigente, validada bajo el Tenant propietario activo; solo avisos genéricos y sin contenido CAE"),
        ["src/CaeManager.Infrastructure/Comunicaciones/AvisosConversacionesCriticasHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "Enumeración propia de Tenants, un ámbito y scopes separados por conversación para reintentar avisos pendientes"),
        // ── DELEGACIÓN O CLIENTE YA VALIDADO (Application) ──────────────────────────
        ["src/CaeManager.Application/ApiKeys/Commands/GenerarClaveApi/GenerarClaveApiCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "delegacion.TenantClienteId, tras cargar y autorizar la Delegación"),
        ["src/CaeManager.Application/ApiKeys/Commands/RevocarClaveApi/RevocarClaveApiCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "delegacion.TenantClienteId, tras cargar y autorizar la Delegación"),
        ["src/CaeManager.Application/ApiKeys/Queries/ObtenerClavesApi/ObtenerClavesApiQuery.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "delegacion.TenantClienteId, tras cargar y autorizar la Delegación"),
        ["src/CaeManager.Application/Dashboard/Queries/ObtenerDashboardEjecutivoQuery.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "cliente.TenantId, del Cliente resuelto dentro del fan-out ya acotado a la cartera del operador"),
        ["src/CaeManager.Application/Dashboard/Queries/ObtenerCuadroDireccionQuery.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "cliente.TenantId, mismo fan-out que ObtenerDashboardEjecutivoQuery y solo si AlcanzaElTenantEnteroAsync; y ObtenerTenantOrigenIdAsync() del propio usuario para leer el catálogo de carteras de su organización (mismo criterio que ObtenerOperacionesSinPrincipalQuery)"),
        ["src/CaeManager.Application/Dashboard/Queries/ObtenerSerieCuadroDireccionQuery.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "cliente.TenantId, mismo fan-out que ObtenerCuadroDireccionQuery: ObtenerClientesAutorizadosQuery y solo si AlcanzaElTenantEnteroAsync; y el Tenant de origen del Operador CAE que devuelve AutorizacionTarifasOperadorCae.OperadorQueGestionaAsync (Administrador o Dirección CAE ahí) para leer sus tarifas y las vigencias de sus Asignaciones de Operación"),
        ["src/CaeManager.Application/Dashboard/Queries/ObtenerEmpresasGestionadasDelMesQuery.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "el Tenant de origen del propio usuario (ObtenerTenantOrigenIdAsync), que es el Operador CAE: lee las vigencias de sus Asignaciones de Operación externas (AutorizacionTarifasOperadorCae.VigenciasPorTenantBeneficiarioAsync) tras AutorizacionCuadroDireccion.ExigirLecturaAsync (la Facturación, el detalle y el Excel por Empresa y el KPI de extranjeros leen la vigencia de aquí); el filtro de RLS sigue acotando a ese Tenant"),
        ["src/CaeManager.Application/Dashboard/TarifasOperadorCae/TarifasOperadorCae.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "ObtenerTenantOrigenIdAsync() del propio usuario: las tarifas del Operador CAE son filas de su Tenant de origen, y solo se leen o escriben si el rol efectivo ahí es Administrador o Dirección CAE (AutorizacionTarifasOperadorCae)"),
        ["src/CaeManager.Application/Facturacion/LiquidacionesOperadorCae/CobrosLiquidacionOperadorCae.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "el emisor que devuelve IFuenteLiquidacionOperadorCae, que es el Tenant de origen del propio usuario: las marcas de cobro de la liquidación del Operador CAE son filas de ese Tenant; se leen si el rol efectivo ahí es Administrador, Dirección CAE o Coordinador CAE (EmisorQueLeeAsync) y se escriben solo si es Administrador o Dirección CAE (EmisorQueEmiteAsync) y el emisor gestionó a la Empresa en el mes"),
        ["src/CaeManager.Application/Dashboard/TarifasOperadorCae/FuenteLiquidacionOperadorCae.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "ObtenerTenantOrigenIdAsync() del propio usuario, que es el Operador CAE: mira su rol efectivo en ese Tenant (AutorizacionCuadroDireccion.EntraPorRolAsync) y, si entra, lee las vigencias de sus Asignaciones de Operación externas del mes (ObtenerEmpresasGestionadasDelMesQueryHandler.LeerAsync)"),
        ["src/CaeManager.Application/Dashboard/Queries/ObtenerComunicacionesCuadroDireccionQuery.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "cliente.TenantId, mismo fan-out que ObtenerCuadroDireccionQuery: ObtenerClientesAutorizadosQuery y solo si AlcanzaElTenantEnteroAsync"),
        // D-6 b, 2026-11-20 (R-3): la única fábrica del ámbito de la vista unificada de Comunicaciones.
        ["src/CaeManager.Application/Comunicaciones/VistaUnificada/AmbitoTenantAutorizado.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "tenantId re-comprobado justo antes con PredicadoVistaUnificada.AutorizaAsync y un ahora nuevo (origen solo si OrigenGestionadoAsync; si no, Asignación de Operación Outbound vigente y, para el Gestor CAE, Asignación de Cartera vigente), sin vía heredada (marca AmbitoSinViaHeredada) y solo lectura"),
        ["src/CaeManager.Application/Dashboard/Queries/ObtenerGestionesPorDiaCuadroDireccionQuery.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "cliente.TenantId, mismo fan-out que ObtenerCuadroDireccionQuery: ObtenerClientesAutorizadosQuery y solo si AlcanzaElTenantEnteroAsync"),
        ["src/CaeManager.Application/Dashboard/Queries/ObtenerExtranjerosDelMesQuery.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "cliente.TenantId, mismo fan-out que ObtenerCuadroDireccionQuery: ObtenerClientesAutorizadosQuery y solo si AlcanzaElTenantEnteroAsync; y ObtenerTenantOrigenIdAsync() del propio usuario para los nombres de los Gestores CAE de su organización"),
        ["src/CaeManager.Application/Dashboard/Queries/ObtenerKpisGlobalesQuery.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "cliente.TenantId, mismo fan-out que ObtenerDashboardEjecutivoQuery"),
        ["src/CaeManager.Application/Bandeja/Queries/ObtenerMiTrabajoAgregado/ObtenerMiTrabajoAgregadoQuery.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "tenant.TenantId, de ObtenerClientesAutorizadosQuery (cartera o delegación ya autorizadas), mismo fan-out que ObtenerKpisGlobalesQuery"),
        ["src/CaeManager.Application/AsistenteIa/Candidatos/ObtenerCandidatosAsistenteQuery.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "tenant.TenantId, de ObtenerClientesAutorizadosQuery, mismo fan-out que ObtenerMiTrabajoAgregadoQuery; nunca el Tenant que nombre el texto de la orden"),
        ["src/CaeManager.Application/AsistenteIa/Candidatos/ComprobarInstruccionIaCarteraQuery.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "tenant.TenantId, de ObtenerClientesAutorizadosQuery, todos los autorizados; solo lee la instrucción de tratamiento con IA de cada Tenant"),
        ["src/CaeManager.Web/Features/Tenants/LogoTenantEndpoints.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "id del Tenant pedido, solo tras ObtenerLogoTenantQuery autorizarlo con el predicado del selector (TenantsBeneficiariosAutorizados) o como objetivo de la Sesión Privilegiada; solo abre el blob del logo (contrato del selector de Tenant, I13)"),
        ["src/CaeManager.Application/Tenants/Commands/AbrirAccesoSoporte/AbrirAccesoSoporteCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "delegacion.TenantClienteId, tras cargar y autorizar la Delegación de soporte"),
        ["src/CaeManager.Application/Tenants/Commands/CerrarAccesoSoporte/CerrarAccesoSoporteCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "delegacion.TenantClienteId, tras cargar y autorizar la Delegación de soporte"),
        ["src/CaeManager.Application/Tenants/Commands/ReactivarDelegacionTenant/ReactivarDelegacionTenantCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "delegacion.TenantClienteId, tras autorizar al Administrador del Tenant propietario en su Tenant de origen, con ese Tenant activo (AdministradorQueReactiva, decisión SEG-7 del 2026-10-31); la transacción entera se abre en el Tenant propietario y guarda la operación y las carteras restauradas"),
        ["src/CaeManager.Application/Tenants/EquipoDelOperadorCaeExterno.cs"] =
            new(Categoria.TenantDeOrigenDelUsuario, "el Tenant de origen del usuario (ICurrentUserService.ObtenerTenantOrigenIdAsync), en sus dos llamadas: al revocar, y solo si coincide con el Operador CAE externo; y en AlcanceDeLecturaAsync, la lectura de Outbound de ObtenerDelegacionesQuery y ObtenerPersonasConCarteraQuery, recortada por Tenant operado entero o por cartera viva. Lee el rol de su propia cuenta (rol efectivo confirmado en Identity), las Asignaciones de Operación del Tenant entero de su organización (TenantsBeneficiariosAutorizados.OperacionesDelTenantEnteroDeLaOrganizacion), el equipo del Coordinador CAE y las carteras vivas en origen, mismo criterio que ContextoOperadorCae y AutoridadSobreCarteraDeGestorCae; no ensancha nada, solo estrecha"),
        ["src/CaeManager.Application/Tenants/Commands/DesactivarDelegacionTenant/DesactivarDelegacionTenantCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "delegacion.TenantClienteId, tras cargarla y autorizar al equipo del Operador CAE externo en origen con alcance sobre el Tenant propietario (EquipoDelOperadorCaeExterno; las de Soporte, por DelegacionAdministrablePorElUsuarioAsync) y comprobar que el Tenant activo es esa casa o el propietario; solo guarda el cierre de la Asignación de Operación del Tenant propietario al revocar"),
        ["src/CaeManager.Application/Tenants/Commands/CrearClienteDelegante/CrearClienteDeleganteCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "tenantCliente.Id, del Tenant recién creado por el propio comando en la misma transacción"),
        ["src/CaeManager.Application/Tenants/Commands/CrearOperadorCaeExterno/CrearOperadorCaeExternoCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "Tenant creado o resuelto por nombre tras verificar la concesión global y el origen. En la reemisión inicial se excluye la organización de plataforma y se exige la única cuenta de Administración habilitada, aún pendiente, bajo el candado de Administradores del Tenant."),
        ["src/CaeManager.Application/Tenants/Commands/CrearTenantPropietarioDeOperadorCaeExterno/CrearTenantPropietarioDeOperadorCaeExternoCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "tenantPropietario.Id, del Tenant recién creado por el propio comando tras la autorización global (PuedeGlobalmenteAsync) y la validación del Operador, en la misma transacción"),
        ["src/CaeManager.Application/Operaciones/IncorporacionCartera/Commands/AceptarSolicitudIncorporacionCarteraCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "solicitud.PropietarioTenantId, tras cargar la solicitud filtrada por el Operador CAE de origen y autorizar al Coordinador CAE por su rol en ese origen"),
        ["src/CaeManager.Application/Operaciones/ApoyoCartera/Commands/AceptarPropuestaApoyoCarteraCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "propuesta.PropietarioTenantId, tras cargar la propuesta filtrada por el Operador CAE de origen, exigir que el actor sea su destinatario y releer, bajo el candado compartido, las cuentas de destinatario y proponente. De la petición solo sale el id de la propuesta"),
        ["src/CaeManager.Application/Operaciones/ApoyoCartera/Commands/TerminarApoyoCarteraCommands.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "actor.OperadorTenantId, el Tenant de origen del propio usuario (ContextoOperadorCae o AutoridadSobreCarteraDeGestorCae, con el rol leído en Identity); y propuesta.PropietarioTenantId, tras cargar la propuesta filtrada por ese Operador CAE de origen y decidir, ya con el candado, que el actor es el Gestor CAE de apoyo, quien la propuso o quien tiene autoridad para revocarla. De la petición solo sale el id de la propuesta"),
        ["src/CaeManager.Application/Operaciones/ApoyoCartera/AvisoDeApoyoDeCartera.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "propuesta.OperadorTenantId, de la propuesta que el comando llamante ya cargó filtrada por el Operador CAE de origen del actor y cuya aceptación o fin ya confirmó: es ese mismo Tenant de origen, donde se sella el aviso. Ningún Guid llega de la petición"),
        ["src/CaeManager.Application/Operaciones/ApoyoCartera/Queries/ObtenerApoyosDeCarteraQuery.cs"] =
            new(Categoria.TenantDeOrigenDelUsuario,
                "ObtenerTenantOrigenIdAsync() del propio usuario, para leer su rol en Identity, los apoyos de su Operador CAE y los nombres de su propia organización; no ensancha nada (mismo criterio que ContextoOperadorCae)"),
        ["src/CaeManager.Application/Operaciones/IncorporacionCartera/Commands/RevocarIncorporacionCarteraCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "solicitud.PropietarioTenantId, tras cargar la solicitud filtrada por el Operador CAE de origen y autorizar al Coordinador CAE o al propio Gestor CAE solicitante"),
        ["src/CaeManager.Application/Usuarios/Commands/CrearUsuario/CrearUsuarioCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "operacion.PropietarioTenantId, de ICatalogoIncorporacionCartera.ObtenerAsignablesAsync del Operador CAE de origen de quien da el alta, tras autorizarlo por AutoridadSobreCuentas; nunca el Guid que envía la página"),
        ["src/CaeManager.Application/Usuarios/Commands/AsignarCarteraGestorCae/AsignarCarteraGestorCaeCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "propietarioTenantId de cada empresa a asignar (de ICatalogoIncorporacionCartera.ObtenerAsignablesAsync) o a retirar (de ObtenerCarteraUniversalAsync del propio Gestor CAE), ambos del Operador CAE de origen tras AutoridadSobreCarteraDeGestorCae, que además se repite dentro del candado. Nunca un Guid de la página"),
        ["src/CaeManager.Application/Usuarios/Commands/CambiarActivacionUsuario/CambiarActivacionUsuarioCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "propietarioTenantId de cada Tenant beneficiario de ObtenerCarteraUniversalAsync del Gestor CAE desactivado, y de ObtenerOperacionesDondeEsPrincipalAsync, ambos del Operador CAE de origen de quien desactiva, solo cuando ese origen es el Tenant activo y tras AutoridadSobreCuentas y AutoridadSobreCarteraDeGestorCae bajo el candado exclusivo de la cuenta; el mismo propietarioTenantId sirve para leer la línea Outbound de ese Tenant beneficiario (D3) antes de traspasarle la cartera. Nunca un Guid de la página"),
        ["src/CaeManager.Application/Usuarios/Commands/AsignarCarteraGestorCae/ResponsabilidadInboundGestorCaeCommands.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "tenantTceId de la petición, solo tras validarlo desde el Tenant de origen: al asignar, IResponsabilidadInbound.TieneOperacionVigenteAsync del Operador CAE de origen; al retirar, ObtenerDelGestorAsync del propio Gestor CAE; ambos tras AutoridadSobreCarteraDeGestorCae, que se repite dentro del candado (Q25, PR-6)"),
        ["src/CaeManager.Application/Usuarios/Commands/CambiarActivacionUsuario/AvisoDeCarteraSinGestorCae.cs"] =
            new(Categoria.TenantDeOrigenDelUsuario,
                "operadorTenantId que le pasa CambiarActivacionUsuarioCommand: el Tenant de origen de quien desactiva, igual al Tenant activo y propietario de la cuenta desactivada; sella la notificación de sus Administradores como los avisos de apoyo de cartera"),
        ["src/CaeManager.Application/Usuarios/Commands/AsignarCarteraGestorCae/AutoridadSobreCarteraDeGestorCae.cs"] =
            new(Categoria.TenantDeOrigenDelUsuario,
                "ObtenerTenantOrigenIdAsync() del propio usuario, en sus dos llamadas (la autoridad sobre un Gestor CAE y, desde I4, ResolverActorAsync para revocar un apoyo): para leer su rol en Identity y la cuenta del Gestor CAE en la propia organización; no ensancha nada (mismo criterio que ContextoOperadorCae)"),
        ["src/CaeManager.Application/Usuarios/Commands/DesignarGestorCaePrincipal/DesignarGestorCaePrincipalCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "ObtenerTenantOrigenIdAsync() del propio usuario, para leer su rol en Identity y las carteras de su Operador CAE; y destino.PropietarioTenantId, de ICatalogoIncorporacionCartera.ObtenerCarterasVivasAsync de ese Operador CAE de origen, tras autorizar al actor (las líneas Outbound de D3 se leen en EscaladoDePrincipalDeCartera). De la petición solo salen la Asignación de Operación y la persona"),
        ["src/CaeManager.Application/Operaciones/RelevoDePrincipalDeCartera.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "operadorTenantId, el Tenant de origen que el comando llamante ya resolvió y autorizó; y operacion.PropietarioTenantId, de ICatalogoIncorporacionCartera.ObtenerOperacionesDondeEsPrincipalAsync de ese Operador CAE. Ningún Guid llega de la petición"),
        // I5 (ADR-011 § 2.7, enmienda 2026-10-08, punto 4): alerta «sin principal», escalado y «Asumir».
        ["src/CaeManager.Application/Operaciones/EscaladoDePrincipalDeCartera.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "operadorTenantId, tres veces: el Operador CAE de la Asignación de Operación que el comando llamante ya resolvió y autorizó (su Tenant de origen, o el de la operación que acaba de abrir tras validar al Operador CAE). Sirve para contar en Identity las cuentas activas de cada perfil de ese Operador CAE y para leer su línea Outbound (D3); y cada Tenant beneficiario de ICatalogoIncorporacionCartera.ObtenerAsignablesAsync de ese Operador CAE, para leer su línea Outbound (D3, R1). BeneficiariosDondeSePuedeAsumirAsync lo llaman también AsumirPrincipalDeOperacionCommand y ObtenerOperacionesSinPrincipalQuery, con el Tenant de origen ya resuelto y autorizado y los Tenants beneficiarios de ese mismo catálogo. Ninguno llega de la petición"),
        ["src/CaeManager.Application/Usuarios/Commands/AsumirPrincipalDeOperacion/AsumirPrincipalDeOperacionCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "ObtenerTenantOrigenIdAsync() del propio usuario, para leer su rol en Identity y las operaciones de su Operador CAE (las líneas Outbound de D3 se leen en EscaladoDePrincipalDeCartera); y decision.PropietarioTenantId, de ICatalogoIncorporacionCartera.ObtenerAsignablesAsync de ese Operador CAE de origen, tras autorizar a quien asume por su perfil leído en Identity. De la petición solo llega el identificador de la Asignación de Operación"),
        ["src/CaeManager.Application/Usuarios/Queries/ObtenerOperacionesSinPrincipal/ObtenerOperacionesSinPrincipalQuery.cs"] =
            new(Categoria.TenantDeOrigenDelUsuario,
                "ObtenerTenantOrigenIdAsync() del propio usuario, para leer su rol en Identity y el catálogo de carteras de su propia organización; no ensancha nada (mismo criterio que ObtenerPersonasConCarteraQuery). Las líneas Outbound con que decide si ofrece «Asumir» (D3, R1) se leen en EscaladoDePrincipalDeCartera"),
        ["src/CaeManager.Application/Usuarios/Queries/ObtenerPersonasConCartera/ObtenerPersonasConCarteraQuery.cs"] =
            new(Categoria.TenantDeOrigenDelUsuario,
                "alcance.OrigenTenantId, el Tenant de origen del propio usuario que devuelve EquipoDelOperadorCaeExterno.AlcanceDeLecturaAsync tras confirmar su rol en Identity, para leer las carteras vivas de su organización (recortadas por ese alcance) y los nombres de su propia organización; no ensancha nada (mismo criterio que ContextoOperadorCae). Las líneas Outbound con que decide si se puede designar principal donde no lo hay (D3, R1) se leen en EscaladoDePrincipalDeCartera"),
        ["src/CaeManager.Application/Usuarios/Queries/ObtenerEquipoDeCoordinador/ObtenerEquipoDeCoordinadorQuery.cs"] =
            new(Categoria.TenantDeOrigenDelUsuario,
                "ObtenerTenantOrigenIdAsync() del propio Coordinador CAE, para leer su rol en Identity y la lista de su equipo en la propia organización; no ensancha nada (mismo criterio que ContextoOperadorCae)"),
        ["src/CaeManager.Application/Tenants/Queries/ObtenerActividadSoporte/ObtenerActividadSoporteQuery.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "delegacion.TenantClienteId, en OR con la vía del cliente visitado (ver UsosDeEsPlataformaCongeladosTests)"),
        ["src/CaeManager.Application/Tenants/Queries/ObtenerOperadoresCaeExternos/ObtenerOperadoresCaeExternosQuery.cs"] =
            new(Categoria.AdminPlataformaVerificadoPorConcesion, "operador.Id de cada Operador CAE externo que la propia consulta enumera (Tenants con PuedeActuarComoOperadorCaeExterno), solo tras IAutorizacionAdminPlataforma.PuedeGlobalmenteAsync, la capacidad global que cubre a todos ellos; solo lee las delegaciones OperadorExterno de ese Operador bajo la RLS de DelegacionesTenant"),
        // D-6 b, R-2: el ámbito se abre y se cierra dentro de RegistrarCambioAsync, solo para el INSERT del registro
        // (RegistroCambioContextoServiceTests fija que no sale de la llamada, ni con éxito ni con excepción).
        ["src/CaeManager.Application/Auditoria/RegistroCambioContextoService.cs"] =
            new(Categoria.DelegacionOClienteYaValidado,
                "tenantDestinoId, el Tenant al que se cambia de contexto, ya autorizado por quien llama con el predicado del selector (ClienteActivoEndpoints.CambiarAsync con TenantsBeneficiariosAutorizados, o TenantBeneficiarioPorDefectoMiddleware con OperacionQueAutorizaAsync) o el Tenant de origen del propio usuario; solo inserta el RegistroAuditoria del cambio, antes de emitir la cookie"),

        // ── JOB DE FONDO SOBRE ENUMERACIÓN PROPIA (Infrastructure, HostedServices) ──
        ["src/CaeManager.Infrastructure/Alertas/EnvioAlertasVencimientoHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre todos los tenants desde el propio servicio"),
        ["src/CaeManager.Infrastructure/DocumentosIa/ProcesadorAnalisisDocumentoHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "3 llamadas — tenantId del trabajo reclamado por SKIP LOCKED, nunca de un parámetro de petición"),
        ["src/CaeManager.Infrastructure/Exportacion/GeneradorExportacionCompletaHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre los Tenants no de plataforma desde el propio servicio (exportación completa en autoservicio, #2008); dentro, cada solicitud se lee bajo RLS de ese Tenant y se reclama con SKIP LOCKED, nunca de un parámetro de petición"),
        ["src/CaeManager.Infrastructure/Operaciones/ExpiracionAsignacionesHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre todos los Tenants (activos y suspendidos) desde el propio servicio, un CreateScope por Tenant propietario (2026-09-23: sin él, cae_app_runtime veía cero filas de AsignacionesOperacion/AsignacionesCartera)"),
        ["src/CaeManager.Infrastructure/Proyectos/CierreEventosTerminadosHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre todos los Tenants (activos y suspendidos) desde el propio servicio, un CreateScope por Tenant propietario, mismo patrón que ExpiracionAsignacionesHostedService (2026-10-16: cierre automático de eventos terminados)"),
        ["src/CaeManager.Infrastructure/Dashboard/CierreMensualCuadroDireccionHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre todos los Tenants desde el propio servicio, un CreateScope por Tenant beneficiario, mismo patrón que CierreEventosTerminadosHostedService (2026-10-18: cierre mensual del Cuadro de dirección)"),
        ["src/CaeManager.Infrastructure/EstadoMaterializado/ColaEstadoMaterializadoHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre todos los Tenants desde el propio servicio, un CreateScope por Tenant propietario, mismo patrón que CierreEventosTerminadosHostedService (2026-10-24: cola y relleno del estado materializado, PR 4b)"),
        ["src/CaeManager.Infrastructure/BandejaSalida/DespachadorBandejaSalida.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "5 llamadas — tenantId del bucle de DespachadorBandejaSalidaHostedService, que recorre todos los Tenants desde el propio servicio; un ámbito y un CreateScope por fase (reclamo, lectura, cada suscriptor, cierre y anotación del fallo de un evento aislado del lote) del despacho de la bandeja de salida de ese Tenant propietario (IN-41b), nunca de un parámetro de petición"),
        ["src/CaeManager.Infrastructure/Inbound/Caducidades/CaducidadesInboundHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre todos los Tenants desde el propio servicio, un CreateScope por Tenant propietario, mismo patrón y misma identidad que CambioDeDiaEstadoMaterializadoHostedService (IN-42, 2026-12-05: servicio diario que publica RecalcularCumplimientoInbound en la bandeja de todos los Tenants sin consultar C-1. La emisión de hechos de caducidad sigue condicionada a C-1)"),
        ["src/CaeManager.Infrastructure/Inbound/Validacion/AplicacionDecisionesInboundHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre todos los Tenants desde el propio servicio; dentro, un ámbito de servicios por decisión con la identidad de su autor, que solo se abre si es de ese mismo Tenant (2026-12-26, issue 761)"),
        ["src/CaeManager.Infrastructure/EstadoMaterializado/CambioDeDiaEstadoMaterializadoHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre todos los Tenants desde el propio servicio, un CreateScope por Tenant propietario, mismo patrón y misma identidad que ColaEstadoMaterializadoHostedService (2026-10-24: pasada de medianoche, reposición y cotejo nocturno del estado materializado, PR 5)"),
        ["src/CaeManager.Infrastructure/EstadoMaterializado/EncoladoTrasAmbitoSinRecalculo.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId de los Tenants que el detector anotó en el ámbito sin recálculo de una siembra, un CreateScope por Tenant propietario; solo encola su recálculo entero (2026-10-24, PR 4b)"),
        ["src/CaeManager.Application/Dashboard/ReabrirMesCuadroDireccionCommand.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "request.TenantBeneficiarioId, solo tras comprobar que está en ObtenerClientesAutorizadosQuery; después exige AlcanzaElTenantEnteroAsync"),
        ["src/CaeManager.Infrastructure/FileStorage/RecuentoArchivosSinDuenoHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre todos los Tenants (activos y suspendidos) desde el propio servicio, un CreateScope por Tenant propietario, mismo patrón que CierreConversacionesResueltasHostedService; solo cuenta archivos y está apagado de serie"),
        ["src/CaeManager.Infrastructure/Comunicaciones/CierreConversacionesResueltasHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre todos los Tenants (activos y suspendidos) desde el propio servicio, un CreateScope por Tenant propietario, mismo patrón que CierreEventosTerminadosHostedService (2026-10-17: cierre automático de conversaciones 4 días Resueltas)"),
        ["src/CaeManager.Infrastructure/Documentos/ConciliacionAcreditacionesEmpresaHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre todos los Tenants (activos y suspendidos) desde el propio servicio, un CreateScope por Tenant propietario, mismo patrón que CierreConversacionesResueltasHostedService (2026-11-08: conciliación de la regla A-1, apagada por defecto)"),
        ["src/CaeManager.Infrastructure/Comunicaciones/PropuestaRecordatoriosConversacionHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre todos los Tenants (activos y suspendidos) desde el propio servicio, un CreateScope por Tenant propietario, mismo patrón que CierreConversacionesResueltasHostedService (2026-10-18: propuesta de recordatorio a los 2 días laborables de espera de respuesta externa)"),
        ["src/CaeManager.Infrastructure/Comunicaciones/LecturaVegaAdjuntosHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre los Tenants activos desde el propio servicio, un CreateScope por Tenant propietario; dentro, solo los adjuntos de entrada sin lectura de ese Tenant (DN-K, 2026-11-22: lectura por Vega en segundo plano, inactiva por LecturaVegaAdjunto:Activa y ExtraccionDocumentoAdjunto:Activa)"),
        ["src/CaeManager.Infrastructure/Integraciones/AvisoCorreoRetenidoHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre los Tenants activos desde el propio servicio, un CreateScope por Tenant propietario, mismo patrón que RedaccionPayloadWebhookHostedService (2026-12-24: aviso al Administrador del correo retenido fuera de plazo)"),
        ["src/CaeManager.Infrastructure/Integraciones/IngestaWebhookHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "4 llamadas — tenantId del EventoWebhook ya persistido con su tenant resuelto por el paso de verificación previo"),
        ["src/CaeManager.Infrastructure/Integraciones/IngestaWebhookWhatsAppHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "4 llamadas — mismo patrón que IngestaWebhookHostedService (gate del interruptor, bucle principal, recuperación de estancados y registro de ejecución), completado en salud de plataforma (A-06, 2026-09-02)"),
        ["src/CaeManager.Infrastructure/Integraciones/RecuperacionHuecoCorreoHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre los Tenants activos desde el propio servicio, un CreateScope por Tenant propietario; dentro, solo las conexiones con marca de hueco de ese Tenant (issue #2124, 2026-11-15: recuperación del hueco de correo de Microsoft 365)"),
        ["src/CaeManager.Infrastructure/Integraciones/RedaccionPayloadWebhookHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del EventoWebhook que procesa"),
        ["src/CaeManager.Infrastructure/Integraciones/RenovacionSuscripcionWebhookHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "3 llamadas — tenantId del bucle que recorre los Tenants desde el propio servicio: en los activos, una para completar la identidad de los buzones antiguos, en su propio ámbito, y otra para renovar sus suscripciones; en los no activos, una para el barrido de la guarda transitoria de buzones compartidos, sin verificar ni renovar (2026-11-09)"),
        ["src/CaeManager.Infrastructure/Integraciones/ReintentoVerificacionIdentidadBuzonHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre los Tenants activos desde el propio servicio, un CreateScope por Tenant propietario, mismo patrón que RenovacionSuscripcionWebhookHostedService (2026-11-09: reintento acotado de la verificación de identidad de los buzones de Microsoft 365, para que un fallo transitorio no bloquee la conexión hasta el ciclo diario siguiente)"),
        ["src/CaeManager.Infrastructure/Retencion/RetencionHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "3 llamadas — tenantId del bucle que recorre todos los tenants activos desde el propio servicio (HO-084-01, REC-084)"),
        ["src/CaeManager.Infrastructure/VigilanciaNormativa/VigilanciaNormativaBoeHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "2 llamadas — tenantId del bucle que recorre todos los tenants desde el propio servicio, y el Tenant de plataforma leído del catálogo para guardar los avisos globales con su auditoría"),
        ["src/CaeManager.Infrastructure/Visitas/VigilanciaVisitasUrgentesHostedService.cs"] =
            new(Categoria.JobDeFondoSobreEnumeracionPropia, "tenantId del bucle que recorre todos los tenants desde el propio servicio"),

        // ── CREDENCIAL VERIFICADA INMEDIATAMENTE ANTES ──────────────────────────────
        ["src/CaeManager.Infrastructure/Autenticacion/ApiKeyAuthenticationHandler.cs"] =
            new(Categoria.CredencialVerificadaInmediatamenteAntes, "clave.TenantId, tras validar el hash de la clave de API recibida"),
        ["src/CaeManager.Infrastructure/Autenticacion/EmisorTokenClaveIntegracion.cs"] =
            new(Categoria.CredencialVerificadaInmediatamenteAntes, "tenantId, resuelto por la función a partir del hash del secreto recibido"),
        ["src/CaeManager.Infrastructure/Autenticacion/ClaveIntegracionAuthenticationHandler.cs"] =
            new(Categoria.CredencialVerificadaInmediatamenteAntes, "carga.TenantId, del token que Data Protection acaba de verificar"),
        ["src/CaeManager.Infrastructure/Integraciones/WebhookTenantResolver.cs"] =
            new(Categoria.IdentificacionWebhookSinSesion, "tenantId, resuelto por la función de la conexión; solo se lee la suscripción para verificar su secreto"),
        ["src/CaeManager.Infrastructure/Integraciones/WebhookWhatsAppTenantResolver.cs"] =
            new(Categoria.IdentificacionWebhookSinSesion, "tenantId, resuelto por la función del PhoneNumberId; solo se lee la conexión de esa línea"),
        ["src/CaeManager.Web/Api/Integraciones/WebhookMicrosoft365Endpoints.cs"] =
            new(Categoria.CredencialVerificadaInmediatamenteAntes, "verificacion.TenantId, tras IWebhookTenantResolver.VerificarAsync comprobar clientState y subscriptionId"),
        ["src/CaeManager.Web/Api/Integraciones/WebhookWhatsAppEndpoints.cs"] =
            new(Categoria.CredencialVerificadaInmediatamenteAntes, "verificacion.TenantId, tras verificar la firma del webhook de WhatsApp"),
        ["src/CaeManager.Application/Comercial/Common/ProcesadorWebhookSuscripcion.cs"] =
            new(Categoria.CredencialVerificadaInmediatamenteAntes, "tenant.Id, de la fila de Tenants vinculada en la base a la Subscription, tras verificar el endpoint la firma de Stripe; envuelve solo el guardado"),

        // ── BOOTSTRAP O SIEMBRA ──────────────────────────────────────────────────────
        ["src/CaeManager.Infrastructure/Persistence/Seed/PlantillasRespuestaSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "tenantId procede del catálogo de Tenants propietarios leído con el contexto administrativo; solo instala las nueve Macros estáticas, sin datos de conversaciones"),
        ["src/CaeManager.Infrastructure/FileStorage/ReparacionAdjuntosTemporales.cs"] =
            new(Categoria.BootstrapOSiembra, "TenantId de la propia fila referenciada (o el Id del Tenant para su logo), leída con el contexto administrativo en el modo manual --reparar-adjuntos-temporales; solo cambia la ruta del adjunto de esa fila"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/AsignacionesOperativasBackfillSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "tenants[0].Id, de la lista de tenants ya sembrados por el propio arranque"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/DatosPruebaSeeder.cs"] =
            new(Categoria.BootstrapOSiembra,
                "2 llamadas — tenant.Id de un tenant que el propio seeder acaba de crear, y " +
                "TenantSeedData.IdPorDefecto en SembrarInstruccionTratamientoIaTenantPrincipalAsync (HO-035-02, REC-035)"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/CarterasDeSiembra.cs"] =
            new(Categoria.BootstrapOSiembra, "tenantId que recibe de la siembra que la llama (el Tenant propietario que ese seeder acaba de crear o localizar), para conceder a sus Gestores CAE sembrados la cartera del Tenant entero por el escritor de asignaciones (D-7)"),
        // PR #2237, ronda 4: la lectura de las operaciones del par se hacía en el ámbito del Operador CAE externo, desde
        // el que posicion_en_la_asignacion no las deja ver sin Tenant de origen (la siembra no tiene usuario); sustituye a
        // la llamada de DelegacionDemoSeeder.AltaTerminadaAsync, que se retira, así que el total de llamadas no crece.
        ["src/CaeManager.Infrastructure/Persistence/Seed/HistoriaDelParEnSiembra.cs"] =
            new(Categoria.BootstrapOSiembra, "TenantClienteId de la DelegacionTenant del par que le pasa la siembra que la llama (DelegacionDemoSeeder, CoberturaPantallasSeeder), para leer en el Tenant propietario sus Asignaciones de Operación Outbound externas; solo lectura"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/DelegacionDemoSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "13 llamadas — todas sobre Ids de tenants de demo que el propio seeder crea o localiza (3 de ellas, desde P1-M1, para buscar por correo cuentas de esos Tenants bajo la RLS de AspNetUsers; 1, desde la PR #2237, para abrir en el Tenant propietario la Asignación de Operación que nace con el alta de la delegación, que el backfill ya no crea)"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/DelegacionesSoporteSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "6 llamadas — Ids del tenant de plataforma y de tenants de demo, todos resueltos por el propio seeder; dos de ellas, sobre el tenant de plataforma, para leer bajo la RLS de DelegacionesTenant las delegaciones de soporte que el propio seeder reconcilia"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/EscenariosDireccionDemoSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "4 llamadas — Ids del tenant del Operador CAE de la demo y de cada tenant propietario, todos aprovisionados o localizados por el propio seeder por nombre"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/Fichas360DemoSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "3 llamadas — dos sobre el Tenant propietario Pizza Planet de la demo, localizado por nombre (antes y después de resolver a la Gestora CAE), y una sobre el Tenant del Operador CAE externo que tiene cartera vigente en él, leído de esa Asignación de Cartera, para leer su cuenta bajo la RLS de AspNetUsers; inerte salvo DatosPrueba:Fichas360 y rechazada en Producción"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/SiembraDemoDireccionAdministrativa.cs"] =
            new(Categoria.BootstrapOSiembra, "2 llamadas — marcador de datos de demo sobre el Tenant que la propia siembra acaba de crear, localizado por nombre, y el Tenant propietario de cada rama al sembrar su historial de Comunicaciones y su ciclo documental (su Id lo devuelve la propia siembra); solo se alcanza desde el modo de CLI (ver SiembraDemoDireccionSoloDesdeElModoCliTests)"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/SegundoTenantSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "3 llamadas — tenantId del segundo tenant que el propio seeder crea"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/GestorCaeCarteraMultiTenantSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "2 llamadas — el Tenant del Operador CAE externo y cada Tenant beneficiario, que la propia siembra aprovisiona o localiza por nombre (DelegacionDemoSeeder.AprovisionarTenantAsync); inerte salvo DatosPrueba:GestorCaeCarteraMultiTenant y rechazada en Producción"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/CoberturaPantallasSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "4 llamadas — el Tenant del Operador CAE externo de la cobertura (asignar a su equipo a la operación y vincular a sus Gestores CAE con su Coordinador CAE) y cada Tenant propietario (Alfa y Beta), todos aprovisionados o localizados por nombre por la propia siembra (DelegacionDemoSeeder.AprovisionarTenantAsync); inerte salvo DatosPrueba:Cobertura:Activo y rechazada fuera de Development"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/InboundDemoSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "3 llamadas — el Tenant de cada cuenta sembrada al completar una cuenta cortada sin rol y darle el segundo factor de siembra, el Tenant TCE (su cartera, sus contratos de acceso y sus plantillas) y cada Tenant TEC (su documentación y sus autorizaciones de lectura), todos aprovisionados o localizados por nombre por la propia siembra (DelegacionDemoSeeder.AprovisionarTenantAsync); inerte salvo DatosPrueba:Inbound:Activo y rechazada fuera de Development; su núcleo, SembrarLoteInboundAsync, lo alcanza además la vía administrativa, solo desde su modo de CLI (ver InboundDemoSoloDesdeElModoCliTests)"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/AccesoFisicoDemoSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "3 llamadas — el Tenant TCE de la siembra Inbound (primero su credencial, la búsqueda de la Gestora CAE, su contrato de Montajes Moncayo, y después la portería, las evidencias y la credencial) y el Tenant TEC de Montajes Moncayo (la comprobación de la lectura de B-09a2, la lectura de los Documentos originales que la evidencia cita, y la corrección de vigencia del original de la Seguridad Social, su única escritura), los dos localizados por su nombre exigido su marcador de demo; inerte salvo DatosPrueba:Inbound:AccesoFisico (con la siembra Inbound) y rechazada fuera de Development"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/InboundVolumenSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "9 llamadas — el Tenant de cada cuenta sembrada al completarla con el segundo factor de siembra, el Tenant TCE (sus contratos por Notas, la comprobación, solo de lectura, de que sus contratos están sembrados antes de sus evidencias, su Cliente empresarial, sus Centros, sus contratos de acceso, sus exigencias y plantillas, la comprobación de sus evidencias y las evidencias) y cada Tenant TEC (su Empresa propia, sus Trabajadores, sus documentos y sus autorizaciones de lectura, la lectura de lo que las evidencias citan y, después de ellas, la revocación del consentimiento del que el perfil da por revocado), todos aprovisionados o localizados por nombre por la propia siembra (DelegacionDemoSeeder.AprovisionarTenantAsync); inerte salvo DatosPrueba:InboundVolumen:Activo y rechazada fuera de Development"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/InboundDemoAdministrativa.cs"] =
            new(Categoria.BootstrapOSiembra, "4 llamadas — cada Tenant del lote Inbound, localizado por su nombre, para la negativa de datos de otra versión (tipos de salud o una Empresa propia con otro CIF), para saber si le queda algo por sembrar y para la autoverificación (sus recuentos y sus cuentas, bajo la RLS de AspNetUsers); solo lectura, y solo se alcanza desde el modo de CLI (ver InboundDemoSoloDesdeElModoCliTests)"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/CredencialesDemoInboundAdministrativa.cs"] =
            new(Categoria.BootstrapOSiembra, "9 llamadas — el Tenant TCE y el Tenant TEC de Montajes Moncayo del lote Inbound de staging, los dos localizados por su nombre y exigido su marcador de demo (InboundDemoSeeder.RechazarNombresOcupadosPorUnTenantSinMarcadorAsync antes): en el Tenant TEC solo se lee (el consentimiento, la confirmación y las asignaciones de la lectura de B-09a2, los dos Trabajadores, los Documentos originales y sus PDF); en el Tenant TCE se lee lo ya añadido y se añaden la cuenta de portería, su asignación de Centro, las evidencias y las credenciales, y se mide al terminar; solo añade y solo se alcanza desde el modo de CLI --emitir-credenciales-demo-inbound (ver CredencialesDemoInboundSoloDesdeElModoCliTests)"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/LineaInboundDemoSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "1 llamada, en el núcleo privado ContratarLineaDeTenantAsync — el Tenant TCE de la siembra Inbound o el de la siembra de volumen de Inbound, y ningún otro, localizado por su nombre y exigido su marcador de demo, para sellar la única fila que escribe (su línea Inbound del Producto Contratado) con el contexto de bootstrap (DECISION_LOG 2026-11-16, ampliado al de volumen el 2026-12-05); inerte salvo DatosPrueba:Inbound:Activo o DatosPrueba:InboundVolumen:Activo, con DatosPrueba:Activo, y rechazada fuera de Development; el núcleo del Tenant de la siembra Inbound, ContratarLineaAsync, lo alcanza además la vía administrativa, solo desde su modo de CLI (ver InboundDemoSoloDesdeElModoCliTests y LineaInboundDemoSoloSobreSusDosTenantsTests)"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/ParticipanteTecDemoSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "2 llamadas, cada una dentro de un bucle — cada uno de los tres Tenants TEC de la siembra Inbound, localizados por su nombre y exigido su marcador de demo: la primera para sellar su marcador de Tenant TEC participante (Tenants.EsParticipanteTec, con el contexto de bootstrap) y el registro de auditoría que la acompaña; la segunda (DN-1, 2026-12-05), dentro de una sola transacción para los tres, para declarar el CIF determinista de la siembra (no el que tenga hoy su Empresa propia) como CIF del Tenant propietario en CifsPropietarioTenant, con su registro de auditoría con el CIF enmascarado; desde el arranque, inerte salvo DatosPrueba:Inbound:Activo y rechazada fuera de Development; los dos núcleos, MarcarTenantsTecAsync y DeclararCifsTenantsTecAsync, los alcanza además la vía administrativa, solo desde su modo de CLI y con el servicio migrador de staging (decisión de Chris del 2026-12-05; ver InboundDemoSoloDesdeElModoCliTests)"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/ConfirmacionAsignacionesDemoSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "1 llamada, dentro de un bucle — cada Tenant TEC de las siembras Inbound y de volumen, localizado por su nombre y exigido su marcador de demo, para leer y confirmar (Estado y DecididaEnUtc, con el contexto de bootstrap) solo sus asignaciones sembradas pendientes; inerte salvo DatosPrueba:Inbound:Activo o DatosPrueba:InboundVolumen:Activo y rechazada fuera de Development; su núcleo, ConfirmarAsignacionesSembradasAsync, lo alcanza además la vía administrativa, solo desde su modo de CLI (ver InboundDemoSoloDesdeElModoCliTests)"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/LineaOutboundGestionPropiaDemoSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "1 llamada, dentro de un bucle — cada Tenant de demostración de gestión propia de su lista cerrada (hoy el Tenant Beta de la cobertura), localizado por su nombre y exigido su marcador de demo, para sellar la única fila que escribe (su línea Outbound de gestión propia del Producto Contratado) con el contexto de bootstrap, y para las dos lecturas de su guarda de gestión propia (delegación activa de Operador CAE externo y Asignación de Operación externa, sobre filas del propio Tenant), que van dentro de ese mismo ámbito; inerte salvo DatosPrueba:Activo e inerte fuera de Development"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/PilotoOutboundSeeder.cs"] =
            new(Categoria.BootstrapOSiembra, "8 llamadas — el Tenant del Operador CAE externo del piloto (cuatro: las tarifas que aplica a cada Tenant propietario del piloto —plano Comercial; se leen y, solo si el Operador aún no tiene ninguna para ese Tenant, se registran—, vincular a los Gestores CAE con su Coordinadora CAE y sembrar el calendario laboral del equipo, el segundo factor de siembra de su Administrador —la misma llamada, sobre el Tenant de la propia cuenta, da el suyo al Administrador de T1 y lee el Cliente empresarial al que queda ligada la cuenta de Usuario de Cliente de T1— y la operación heredada) y cada Tenant propietario del piloto (tres: su Asignación de Operación con sus Asignaciones de Cartera —también la del Administrador del Operador CAE externo— y su Encargo de administración de la siembra de demostración, sus datos, y —solo lectura, cuando la fecha de la demostración queda fuera de margen— si su Empresa propia ya existe, para decidir si queda algo por sembrar), más una que comparten los siete: la instrucción de tratamiento de IA de cada uno, borrador de demostración (lee si ya tiene una vigente y, si no, la registra); los Ids los devuelve DelegacionDemoSeeder.AprovisionarTenantAsync al aprovisionar o localizar por nombre del catálogo, o salen de la tabla de Tenants por ese mismo nombre en la lectura, y la siembra se niega antes si uno de esos nombres lo ocupa un Tenant sin marcador de demo; inerte salvo DatosPrueba:PilotoOutbound:Activo y rechazada en Producción"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/PilotoOutboundAutoverificacion.cs"] =
            new(Categoria.BootstrapOSiembra, "2 llamadas, las dos de solo lectura — el Tenant del Operador CAE externo del piloto, localizado por su nombre del catálogo y comprobado su marcador de demo, para leer la cuenta sembrada con la que se mide; y cada Tenant propietario del piloto, localizado por nombre, ya con la identidad de esa cuenta publicada, de modo que las consultas de pantalla aplican su alcance de cartera igual que en una sesión"),
        ["src/CaeManager.Infrastructure/Persistence/Seed/PilotoOutboundRetirada.cs"] =
            new(Categoria.ServicioDePlataformaConGuardaPropia, "tenant.Id de un Tenant del piloto que RetiradaTenantDemoService.ValidarTenantRetirableAsync acaba de validar (nombre en la allowlist de demo y marcador), para leer con identidad no privilegiada las claves de los PDF que se eliminan del almacén antes de retirarlo; solo se alcanza desde el modo de CLI --retirar-piloto-outbound"),
        ["src/CaeManager.Infrastructure/Identity/AlmacenUsuarios.cs"] =
            new(Categoria.IdentificacionDeCuentaSinSesion, "2 llamadas — el Tenant de la cuenta que se busca, se escribe o cuyos roles, claims, accesos externos y tokens se leen (también para RegistroUltimoPasoTotpPostgres), resuelto por app_tenant_de_cuenta / app_cuenta_por_nombre_normalizado / app_cuentas_por_email_normalizado, solo sin Tenant en el contexto y dentro de AmbitoIdentificacionSinTenant"),
        ["src/CaeManager.Infrastructure/Persistence/GeneracionPoliticaExtension.cs"] =
            new(Categoria.IdentificacionDeCuentaSinSesion, "1 llamada — el tenantPropietarioId que recibe es siempre usuario.TenantId de la cuenta cargada con UserManager.FindByIdAsync: en ExtensionAuthenticationHandler, por el UsuarioId del token descifrado y verificado con Data Protection; en EmisorTokenExtension, por el NameIdentifier del principal ya autenticado con cookie. Lee la generación y el plazo de la política de su Tenant propietario (#2294); nunca un Tenant de la petición, de un Workspace operativo derivado ni de una Sesión Privilegiada"),
        ["src/CaeManager.Infrastructure/Identity/TenantClaimsPrincipalFactory.cs"] =
            new(Categoria.IdentificacionDeCuentaSinSesion, "1 llamada — user.TenantId de la cuenta que Identity acaba de cargar, para leer sus roles y la seguridad de acceso de su Tenant propietario al construir el principal"),
        ["src/CaeManager.Infrastructure/Seguridad/VigilanciaInicioSesionService.cs"] =
            new(Categoria.IdentificacionDeCuentaSinSesion, "3 llamadas — user.TenantId de la cuenta que Identity acaba de resolver en el inicio de sesión (o que validó el token «no he sido yo»), para leer la política de países, leer su historial e insertar su RegistroInicioSesion, y avisar al Administrador de su Tenant propietario"),
        ["src/CaeManager.Infrastructure/Identity/RegistroSesionesUsuario.cs"] =
            new(Categoria.IdentificacionDeCuentaSinSesion, "2 llamadas — el Tenant propietario de la cuenta: user.TenantId que SignInManagerCuentaDesactivada acaba de resolver al emitir la cookie, para insertar su SesionUsuario; y cuenta.TenantId leída con AmbitoIdentificacionSinTenant para revocar una o todas sus sesiones, nunca el Tenant del workspace abierto; revocar una sesión exige además, por la RLS (solo_la_propia_cuenta_revoca), que la cuenta firme el contexto, y revocar varias va por app_revocar_sesiones_de_cuenta, que exige ese Tenant firmado"),
        ["src/CaeManager.Infrastructure/DocumentosIa/ReservaLecturasIa.cs"] =
            new(Categoria.DelegacionOClienteYaValidado, "1 llamada — ITenantActual.TenantId de quien llama, sin cambiarlo, para contar y reservar sus lecturas de pago en un ámbito de servicios propio; al cerrar una lectura, el Tenant en el que esa misma instancia la reservó (recordado en memoria, solo para completar esa fila), aunque la sesión ya no lo tenga seleccionado"),
        ["src/CaeManager.Infrastructure/Identity/SelloSeguridadCuenta.cs"] =
            new(Categoria.IdentificacionDeCuentaSinSesion, "1 llamada — user.TenantId que SignInManagerCuentaDesactivada acaba de resolver al emitir la cookie, para comprobar el sello vigente de esa misma cuenta en su Tenant propietario, nunca en el del Workspace operativo derivado abierto"),
        ["src/CaeManager.Web/Program.cs"] =
            new(Categoria.BootstrapOSiembra, "TenantSeedData.IdPorDefecto, constante de siembra del tenant #1, solo en el arranque"),

        // ── SERVICIO DE PLATAFORMA CON GUARDA PROPIA ────────────────────────────────
        ["src/CaeManager.Infrastructure/MultiTenancy/RetiradaTenantDemoService.cs"] =
            new(Categoria.ServicioDePlataformaConGuardaPropia, "tenantId ya comprobado contra la allowlist de nombres de demo del propio servicio"),
        ["src/CaeManager.Infrastructure/Exportacion/ExportacionCompletaTenant.cs"] =
            new(Categoria.ServicioDePlataformaConGuardaPropia, "tenantId del argumento de CLI --exportar-tenant, solo tras exigir contra PostgreSQL que la identidad está sometida a RLS; bajo ese ámbito exige un Actor de Plataforma TALVEG con concesión AdminPlataforma vigente sobre ese Tenant y audita antes de leer, y cada fila se compara otra vez con ese Tenant"),
        ["src/CaeManager.Infrastructure/Persistence/TransaccionDeComando.cs"] =
            new(Categoria.ServicioDePlataformaConGuardaPropia, "1 llamada — el TenantId del RegistroAuditoria que este mismo intento acaba de insertar, ya bajo RLS y con el ámbito que abrió la operación, para comprobar por su Id si esa fila existe tras perder la respuesta del COMMIT; solo lectura, un booleano, y nunca un Tenant de la petición"),
        ["src/CaeManager.Web/Services/TrazaSoporteService.cs"] =
            new(Categoria.ServicioDePlataformaConGuardaPropia, "tenantId del tenant visitado de una sesión de soporte ya abierta y resuelta por ResolverSesionAsync"),

        // ── ADMIN PLATAFORMA VERIFICADO POR CONCESIÓN (Application, REC-035) ────────
        ["src/CaeManager.Application/Cumplimiento/Commands/RegistrarInstruccionTratamientoIaTenantPropietario/RegistrarInstruccionTratamientoIaTenantPropietarioCommand.cs"] =
            new(Categoria.AdminPlataformaVerificadoPorConcesion,
                "request.TenantPropietarioId, tras IAutorizacionAdminPlataforma.PuedeSobreTenantAsync confirmar la capacidad sobre ese tenant"),
        ["src/CaeManager.Application/Cumplimiento/Commands/RevocarInstruccionTratamientoIaTenantPropietario/RevocarInstruccionTratamientoIaTenantPropietarioCommand.cs"] =
            new(Categoria.AdminPlataformaVerificadoPorConcesion,
                "request.TenantPropietarioId, mismo criterio que Registrar"),
        ["src/CaeManager.Application/Cumplimiento/Queries/ObtenerHistoricoInstruccionTratamientoIaTenantPropietario/ObtenerHistoricoInstruccionTratamientoIaTenantPropietarioQuery.cs"] =
            new(Categoria.AdminPlataformaVerificadoPorConcesion,
                "request.TenantPropietarioId, mismo criterio que Registrar — lectura cruzada, no solo escritura"),
        ["src/CaeManager.Application/Cumplimiento/Subencargados/AvisarCambioSubencargadoCommand.cs"] =
            new(Categoria.AdminPlataformaVerificadoPorConcesion,
                "cada Tenant propietario que devuelve ISubencargadoRepository.TenantsPropietariosAsync, tras " +
                "AutorizacionSubencargados.ActorDePlataformaAsync confirmar AdminPlataforma global, 2FA y TOTP (#2010, D-7)"),
        ["src/CaeManager.Application/Cumplimiento/Subencargados/ActivarSubencargadoCommand.cs"] =
            new(Categoria.AdminPlataformaVerificadoPorConcesion,
                "cada Tenant propietario, mismo criterio que Avisar; solo lee si tiene aviso Enviado con plazo (#2010, D-7)"),

        // ── TENANT DE ORIGEN DEL USUARIO (Application) ──────────────────────────────
        ["src/CaeManager.Application/Operaciones/IncorporacionCartera/ContextoOperadorCae.cs"] =
            new(Categoria.TenantDeOrigenDelUsuario,
                "2 llamadas — ObtenerTenantOrigenIdAsync() para leer el rol de sesión en la propia organización, y el OperadorTenantId que esa misma resolución guardó, para las escrituras del Operador CAE"),
    };

    private static readonly Regex LlamadaAEstablecer = new(
        @"AmbitoTenantExplicito\.Establecer\(", RegexOptions.Compiled);

    private static readonly string[] DirectoriosVigilados = ["src"];

    /// <summary>
    /// Analiza el árbol sintáctico (igual que <c>TerminologiaCanonicaTests</c>,
    /// DEC-65/REC-178: "instrumentación léxica/sintáctica, no una regex más
    /// sofisticada") para comprobar que <paramref name="textoFuente"/> declara
    /// al menos un método con el atributo <c>[Fact]</c> aplicado de verdad —
    /// no que la cadena <c>"[Fact]"</c> aparezca en algún sitio del fichero.
    ///
    /// <para>
    /// Reemplaza dos intentos con regex, los dos rechazados por Codex
    /// (2026-09-18): un <c>Contains</c> simple aceptaba <c>// [Fact]</c> en
    /// un comentario o la cadena literal en un mensaje de aserción; anclar la
    /// regex a "sola en su línea" seguía aceptando un comentario de BLOQUE
    /// (<c>/* [Fact] */</c> repartido en varias líneas) o un literal
    /// raw/verbatim multilínea que contuviera esa línea — ninguna regex sobre
    /// texto puede distinguir "dentro de un comentario" de "aplicado a un
    /// método real" sin analizar la sintaxis.
    /// </para>
    /// </summary>
    private static bool DeclaraAlMenosUnMetodoConFact(string textoFuente)
    {
        var root = CSharpSyntaxTree.ParseText(textoFuente).GetRoot();

        return root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Any(metodo => metodo.AttributeLists
                .SelectMany(lista => lista.Attributes)
                .Any(atributo => EsAtributoFact(atributo.Name.ToString())));
    }

    /// <summary>
    /// <c>Fact</c>/<c>FactAttribute</c>, con o sin el prefijo de espacio de
    /// nombres <c>Xunit.</c> — las cuatro formas válidas de escribir el
    /// atributo en C#.
    /// </summary>
    private static bool EsAtributoFact(string nombre) =>
        nombre is "Fact" or "FactAttribute" or "Xunit.Fact" or "Xunit.FactAttribute";

    private static Dictionary<string, int> LlamadasPorFichero()
    {
        var raiz = RaizDelRepositorio();
        var resultado = new Dictionary<string, int>();

        foreach (var directorio in DirectoriosVigilados)
        {
            foreach (var ruta in Directory.EnumerateFiles(
                Path.Combine(raiz, directorio), "*.cs", SearchOption.AllDirectories))
            {
                var contenido = File.ReadAllText(ruta);
                var apariciones = LlamadaAEstablecer.Matches(contenido).Count;
                if (apariciones == 0)
                    continue;

                var relativa = Path.GetRelativePath(raiz, ruta).Replace('\\', '/');
                resultado[relativa] = apariciones;
            }
        }

        return resultado;
    }

    [Fact]
    public void Solo_los_ficheros_de_la_lista_blanca_establecen_un_tenant_explicito()
    {
        var encontrados = LlamadasPorFichero();

        // Guarda del instrumento: si el patrón dejara de reconocer llamadas, la
        // comparación de igualdad de abajo pasaría comparando dos vacíos.
        encontrados.Should().NotBeEmpty(
            "src/ tiene que seguir teniendo llamadas a AmbitoTenantExplicito.Establecer; " +
            "un resultado vacío significa que el patrón ya no ve lo que dice vigilar, no que se hayan retirado todas");

        encontrados.Keys.Should().BeEquivalentTo(Autorizados.Keys,
            "un fichero nuevo que llame a Establecer con un Guid sin verificar cambiaría el tenant activo " +
            "(filtro de EF y RLS) sin que ninguna autorización lo respalde; añadirlo aquí exige escribir de " +
            "dónde sale ese Guid, en el mismo commit que lo introduce");
    }

    [Fact]
    public void El_numero_de_llamadas_por_fichero_no_crece_en_silencio()
    {
        var encontrados = LlamadasPorFichero();

        // Solo se comprueban los ficheros que ya están en la lista blanca: si uno
        // nuevo apareciera, el test anterior ya lo señala con más detalle, y
        // duplicar esa aserción aquí solo generaría dos fallos por el mismo hecho.
        var conocidos = encontrados.Keys.Intersect(Autorizados.Keys);

        var conteoEsperado = new Dictionary<string, int>
        {
            ["src/CaeManager.Infrastructure/DocumentosIa/ProcesadorAnalisisDocumentoHostedService.cs"] = 3,
            // Las cinco con el Tenant del bucle del servicio de fondo: reclamo, lectura del evento, cada suscriptor, cierre y
            // anotación del fallo de un evento cuya lectura o cierre lanzó.
            ["src/CaeManager.Infrastructure/BandejaSalida/DespachadorBandejaSalida.cs"] = 5,
            ["src/CaeManager.Infrastructure/Integraciones/IngestaWebhookHostedService.cs"] = 4,
            ["src/CaeManager.Infrastructure/Integraciones/IngestaWebhookWhatsAppHostedService.cs"] = 4,
            ["src/CaeManager.Infrastructure/Retencion/RetencionHostedService.cs"] = 3,
            // El Tenant de plataforma al guardar los avisos globales, y el Tenant del bucle al publicar el resultado del ciclo.
            ["src/CaeManager.Infrastructure/VigilanciaNormativa/VigilanciaNormativaBoeHostedService.cs"] = 2,
            // Las tres con el Tenant del bucle: completar la identidad de los buzones antiguos y renovar sus suscripciones
            // (Tenants activos), y el barrido de la guarda transitoria (Tenants no activos).
            ["src/CaeManager.Infrastructure/Integraciones/RenovacionSuscripcionWebhookHostedService.cs"] = 3,
            // Las tres con el Tenant de origen de quien pide: rol efectivo, lectura y escritura de sus tarifas.
            ["src/CaeManager.Application/Dashboard/TarifasOperadorCae/TarifasOperadorCae.cs"] = 3,
            // Las dos con el emisor (Tenant de origen de quien pide): lectura y escritura de sus marcas de cobro.
            ["src/CaeManager.Application/Facturacion/LiquidacionesOperadorCae/CobrosLiquidacionOperadorCae.cs"] = 2,
            // Las dos con el Tenant de origen de quien pide: autorizar la revocación (PuedeEnLoteAsync) y la regla de
            // lectura de Outbound (AlcanceDeLecturaAsync).
            ["src/CaeManager.Application/Tenants/EquipoDelOperadorCaeExterno.cs"] = 2,
            // Las dos con el Tenant de origen de quien pide: rol efectivo y vigencias del mes.
            ["src/CaeManager.Application/Dashboard/TarifasOperadorCae/FuenteLiquidacionOperadorCae.cs"] = 2,
            // Una por Tenant beneficiario (fan-out) y otra con el Tenant de origen del Operador CAE que pasó la guarda.
            ["src/CaeManager.Application/Dashboard/Queries/ObtenerSerieCuadroDireccionQuery.cs"] = 2,
            ["src/CaeManager.Application/Dashboard/Queries/ObtenerEmpresasGestionadasDelMesQuery.cs"] = 1,
            ["src/CaeManager.Infrastructure/Persistence/Seed/DelegacionDemoSeeder.cs"] = 13,
            ["src/CaeManager.Infrastructure/Persistence/Seed/DelegacionesSoporteSeeder.cs"] = 6,
            ["src/CaeManager.Infrastructure/Persistence/Seed/SegundoTenantSeeder.cs"] = 3,
            ["src/CaeManager.Infrastructure/Persistence/Seed/GestorCaeCarteraMultiTenantSeeder.cs"] = 2,
            ["src/CaeManager.Infrastructure/Persistence/Seed/EscenariosDireccionDemoSeeder.cs"] = 4,
            ["src/CaeManager.Infrastructure/Persistence/Seed/Fichas360DemoSeeder.cs"] = 3,
            ["src/CaeManager.Infrastructure/Persistence/Seed/CoberturaPantallasSeeder.cs"] = 4,
            ["src/CaeManager.Infrastructure/Persistence/Seed/InboundDemoSeeder.cs"] = 3,
            ["src/CaeManager.Infrastructure/Persistence/Seed/LineaInboundDemoSeeder.cs"] = 1,
            ["src/CaeManager.Infrastructure/Persistence/Seed/InboundVolumenSeeder.cs"] = 9,
            ["src/CaeManager.Infrastructure/Persistence/Seed/ParticipanteTecDemoSeeder.cs"] = 2,
            ["src/CaeManager.Infrastructure/Persistence/Seed/ConfirmacionAsignacionesDemoSeeder.cs"] = 1,
            ["src/CaeManager.Infrastructure/Persistence/Seed/InboundDemoAdministrativa.cs"] = 4,
            ["src/CaeManager.Infrastructure/Persistence/Seed/AccesoFisicoDemoSeeder.cs"] = 3,
            ["src/CaeManager.Infrastructure/Persistence/Seed/CredencialesDemoInboundAdministrativa.cs"] = 9,
            ["src/CaeManager.Infrastructure/Persistence/Seed/PilotoOutboundSeeder.cs"] = 8,
            ["src/CaeManager.Infrastructure/Persistence/Seed/PilotoOutboundAutoverificacion.cs"] = 2,
            ["src/CaeManager.Infrastructure/Identity/AlmacenUsuarios.cs"] = 2,
            ["src/CaeManager.Infrastructure/Identity/TenantClaimsPrincipalFactory.cs"] = 1,
            ["src/CaeManager.Infrastructure/Persistence/GeneracionPoliticaExtension.cs"] = 1,
            ["src/CaeManager.Infrastructure/Persistence/TransaccionDeComando.cs"] = 1,
            ["src/CaeManager.Infrastructure/Seguridad/VigilanciaInicioSesionService.cs"] = 3,
            ["src/CaeManager.Infrastructure/Identity/RegistroSesionesUsuario.cs"] = 2,
            ["src/CaeManager.Infrastructure/Identity/SelloSeguridadCuenta.cs"] = 1,
            ["src/CaeManager.Infrastructure/DocumentosIa/ReservaLecturasIa.cs"] = 1,
            // 2 → 4 → 2 (2026-11-20, D3 R1): sin principal actual, la lectura de la línea Outbound del Tenant de origen y la
            // del Tenant beneficiario pasaron a EscaladoDePrincipalDeCartera.BeneficiariosDondeSePuedeAsumirAsync, la regla
            // única que también aplica «Asumir».
            ["src/CaeManager.Application/Usuarios/Commands/DesignarGestorCaePrincipal/DesignarGestorCaePrincipalCommand.cs"] = 2,
            ["src/CaeManager.Application/Operaciones/RelevoDePrincipalDeCartera.cs"] = 3,
            ["src/CaeManager.Application/Operaciones/ApoyoCartera/Commands/TerminarApoyoCarteraCommands.cs"] = 2,
            ["src/CaeManager.Application/Usuarios/Commands/AsignarCarteraGestorCae/AutoridadSobreCarteraDeGestorCae.cs"] = 2,
            // 2 → 3 (2026-11-19, D3): la lectura de la línea Outbound del Tenant beneficiario de cada cartera a traspasar, con el
            // mismo propietarioTenantId ya validado que la escritura de su cartera.
            // 3 → 4 (2026-12-03, Q25 PR-6): el cierre de cada Asignación de Cartera Inbound de la cuenta desactivada, con
            // el Tenant TCE de IResponsabilidadInbound.ObtenerDelGestorAsync del Operador CAE de origen.
            ["src/CaeManager.Application/Usuarios/Commands/CambiarActivacionUsuario/CambiarActivacionUsuarioCommand.cs"] = 4,
            ["src/CaeManager.Application/Usuarios/Commands/AsignarCarteraGestorCae/ResponsabilidadInboundGestorCaeCommands.cs"] = 1,
            // 2 → 4 (2026-11-20, D3, R1): la lectura de la línea Outbound del Tenant de origen del Operador CAE y la de
            // cada Tenant beneficiario de las operaciones que se asumirían sin baja previa, con esos mismos Guid. Desde la
            // ronda 2 viven en BeneficiariosDondeSePuedeAsumirAsync, la regla única de «Asumir», del primer usuario elegible
            // y de la alerta que ofrece «Asumir».
            ["src/CaeManager.Application/Operaciones/EscaladoDePrincipalDeCartera.cs"] = 4,
            // 2 → 3 → 2 (2026-11-20, D3, R1): la lectura de la línea Outbound del Tenant de origen del Operador CAE pasó a
            // EscaladoDePrincipalDeCartera.BeneficiariosDondeSePuedeAsumirAsync, con la del Tenant beneficiario.
            ["src/CaeManager.Application/Usuarios/Commands/AsumirPrincipalDeOperacion/AsumirPrincipalDeOperacionCommand.cs"] = 2,
            // 1 → 2 (2026-12-23): el aviso Crítico se escribe en la misma transacción que confirma el evento en la conversación.
            // Dentro de ella la conexión conserva el Tenant propietario, así que los destinatarios se leen antes, en otro
            // ámbito. Los dos usan el mismo Operador CAE, ya validado; el segundo solo escribe avisos genéricos.
            ["src/CaeManager.Infrastructure/Comunicaciones/ContextoOperativoConversacionService.cs"] = 2,
            ["src/CaeManager.Infrastructure/Persistence/Seed/SiembraDemoDireccionAdministrativa.cs"] = 2,
            ["src/CaeManager.Infrastructure/Persistence/Seed/DatosPruebaSeeder.cs"] = 2,
            ["src/CaeManager.Application/Operaciones/IncorporacionCartera/ContextoOperadorCae.cs"] = 2,
            ["src/CaeManager.Application/Dashboard/Queries/ObtenerCuadroDireccionQuery.cs"] = 2,
            ["src/CaeManager.Application/Dashboard/Queries/ObtenerExtranjerosDelMesQuery.cs"] = 2,
        };

        foreach (var fichero in conocidos)
        {
            var esperado = conteoEsperado.GetValueOrDefault(fichero, 1);
            encontrados[fichero].Should().Be(esperado,
                $"{fichero} tenía {esperado} llamada(s) a Establecer verificadas una a una; un número " +
                "distinto significa que se añadió o quitó una sin actualizar esta lista");
        }
    }

    /// <summary>
    /// REC-212: sitios fuera de Application que reutilizan la MISMA instancia
    /// de scope/<c>DbContext</c> para <b>más de un tenant</b> sin
    /// <c>CreateScope()</c> entre vueltas — la forma exacta del defecto de
    /// REC-195, aunque aquí ninguno resuelva <c>IAlcanceDatosService</c> (ver
    /// el doc-comment de la clase). Lista cerrada y verificada uno a uno, no
    /// derivada de <see cref="Autorizados"/> por regex: "varias vueltas en el
    /// mismo scope" no se detecta con un patrón de texto sin dar falsos
    /// positivos (un <c>foreach</c> de un seeder que sí crea su propio
    /// contexto por vuelta, por ejemplo).
    ///
    /// Cada entrada exige su propio test de integración que reproduzca —no
    /// solo lea— que la reutilización no envenena nada, igual que
    /// <c>AlcanceMemoizadoPorTenantEnFanOutTests</c> para el fan-out de
    /// Application.
    ///
    /// <para>
    /// <b>Qué comprueba el <c>Fact</c> de abajo y qué NO</b> (revisión de
    /// Codex, 2026-09-18: la primera versión descartaba el nombre del test
    /// con <c>_ = test;</c> sin comprobar nada de él, así que borrar,
    /// renombrar o vaciar el test de reproducción dejaba esto en verde
    /// igual). Ahora comprueba que el fichero de test **existe** y declara
    /// al menos un <c>[Fact]</c> — no que ese test **pase**: eso lo exige el
    /// gate de CI de <c>CaeManager.IntegrationTests</c>, no este proyecto,
    /// que no referencia aquel y no puede ejecutarlo. Y comprueba por
    /// <c>BeSubsetOf</c>, no por igualdad, contra <see cref="Autorizados"/>:
    /// eso valida que esta lista nunca nombre un fichero que no esté en la
    /// lista blanca de arriba, pero **no** detecta que aparezca un candidato
    /// nuevo (un fichero recién añadido a <see cref="Autorizados"/> que
    /// también reutilice su instancia entre varios tenants) sin que nadie lo
    /// añada aquí — eso sigue exigiendo la misma lectura manual que
    /// descubrió a <c>WebhookWhatsAppEndpoints.cs</c>, porque "visita varios
    /// tenants sin <c>CreateScope</c>" no es una propiedad detectable por
    /// regex sin falsos positivos (ver el párrafo de arriba).
    /// </para>
    /// </summary>
    private static readonly Dictionary<string, string> SitiosConVariosTenantsPorInstancia = new()
    {
        ["src/CaeManager.Web/Api/Integraciones/WebhookWhatsAppEndpoints.cs"] =
            "tests/CaeManager.IntegrationTests/MultiTenancy/WebhookLoopSinCreateScopeEntreTenantsTests.cs",
        // El bucle de WebhookWhatsAppEndpoints llama a este resolutor con el mismo DbContext para líneas de
        // Tenants distintos, y cada llamada abre el ámbito de su Tenant (S-C-5). Solo proyecta, sin rastreo.
        ["src/CaeManager.Infrastructure/Integraciones/WebhookWhatsAppTenantResolver.cs"] =
            "tests/CaeManager.IntegrationTests/Integraciones/WebhookTenantResolverTests.cs",
    };

    [Fact]
    public void Los_sitios_con_varios_tenants_por_instancia_tienen_su_test_de_reproduccion()
    {
        SitiosConVariosTenantsPorInstancia.Keys.Should().BeSubsetOf(Autorizados.Keys,
            "esta lista es un recorte de la lista blanca de arriba, nunca puede nombrar un fichero que no esté allí");

        var raiz = RaizDelRepositorio();

        foreach (var (ficheroProduccion, ficheroTest) in SitiosConVariosTenantsPorInstancia)
        {
            var rutaProduccion = Path.Combine(raiz, ficheroProduccion);
            File.Exists(rutaProduccion).Should().BeTrue(
                $"{ficheroProduccion} tiene que seguir existiendo — si se movió o se borró, esta entrada quedó huérfana");

            // Una sola aparición SINTÁCTICA de "Establecer(" no contradice que
            // se ejecute varias veces en tiempo de ejecución — aquí es
            // exactamente eso: UN único using dentro de un foreach sobre los
            // fragmentos del payload, no varias llamadas de texto distintas
            // como en un seeder. Por eso esta lista no se deriva del recuento
            // de Autorizados y hace falta el test de reproducción nombrado
            // arriba, no una comprobación estática, para demostrar que la
            // reutilización del scope entre vueltas no envenena nada.
            LlamadaAEstablecer.IsMatch(File.ReadAllText(rutaProduccion)).Should().BeTrue(
                $"{ficheroProduccion} tiene que seguir llamando a AmbitoTenantExplicito.Establecer — si ya no lo hace, " +
                "esta entrada quedó huérfana");

            var rutaTest = Path.Combine(raiz, ficheroTest);
            File.Exists(rutaTest).Should().BeTrue(
                $"{ficheroTest} tiene que existir — es el test de reproducción que demuestra que {ficheroProduccion} " +
                "no envenena nada; si se borró o se movió sin actualizar esta entrada, la afirmación queda sin comprobar");

            // Análisis sintáctico, no regex (2ª corrección tras Codex,
            // 2026-09-18 — ver el doc-comment de DeclaraAlMenosUnMetodoConFact):
            // exige un FactAttribute aplicado de verdad a un método, no la
            // cadena "[Fact]" en un comentario, una cadena literal o un
            // comentario de bloque multilínea.
            DeclaraAlMenosUnMetodoConFact(File.ReadAllText(rutaTest)).Should().BeTrue(
                $"{ficheroTest} tiene que declarar al menos un método con [Fact] — vaciarlo o convertirlo en una " +
                "clase sin tests pasaría la comprobación de existencia sin demostrar nada");
        }
    }

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        if (actual is null)
            throw new InvalidOperationException(
                "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory);

        return actual.FullName;
    }
}
