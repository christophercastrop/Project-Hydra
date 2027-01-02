using System.Text.RegularExpressions;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using FluentAssertions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Horizonte 2.5 (Project-Hydra-Negocio/MACRO_PLAN_2026-08-13.md § 2.5, regla 2): CLAUDE.md documenta
/// hoy la regla "nada de <c>IgnoreQueryFilters()</c> ni SQL crudo fuera de los
/// usos ya revisados" como convención — nada la hacía cumplir. Este test la
/// convierte en gate.
///
/// El escaneo de líneas vigila los usos directos. Roslyn vigila además quién
/// llama a cada método que recibe SQL o expone la consulta sin materializar,
/// incluso a través de otros envoltorios. Cada llamador necesita su propio
/// motivo y recuento. El SQL debe estar escrito en la llamada.
///
/// Ratchet igual que <see cref="FronterasEntrePersistenciaDeFeaturesTests"/>:
/// se congela cada línea de hoy que usa uno de estos mecanismos, identificada
/// por (ruta relativa, contenido de la línea sin espacios de borde) — no por
/// número de línea, para no romperse con un reformateo que no toca la línea
/// en sí. Como dos usos legítimos distintos pueden compartir literalmente el
/// mismo texto de línea (p. ej. dos <c>.IgnoreQueryFilters()</c> en el mismo
/// archivo, uno por método), la lista blanca guarda cuántas veces se permite
/// cada (ruta, línea) — no solo si se permite — así que una repetición nueva
/// por encima de ese número también hace fallar el test.
/// </summary>
public partial class ProhibicionSqlCrudoYFiltrosIgnoradosTests
{
    /// <summary>
    /// <c>.SqlQuery&lt;</c> se añadió al patrón con la resolución de ClaveApi
    /// bajo RLS (2026-09-21), que introdujo el primer uso del repositorio.
    /// Medido antes de añadirlo: cero apariciones en las tres carpetas
    /// escaneadas, así que el detector CRECE con el uso nuevo en vez de heredar
    /// una lista de infractores preexistentes. Es SQL crudo igual que
    /// <c>FromSqlRaw</c> —rodea a EF y a su filtro global— y su ausencia del
    /// patrón era un hueco: una consulta escrita así no la veía nadie.
    ///
    /// <para>
    /// 2026-09-26: el patrón solo reconocía las formas síncronas
    /// <c>ExecuteSqlRaw(</c>/<c>ExecuteSqlInterpolated(</c>, así que
    /// <c>ExecuteSqlRawAsync(</c>, <c>ExecuteSqlInterpolatedAsync(</c>, las API
    /// de EF Core 7+ <c>FromSql(</c>, <c>ExecuteSql(</c> y
    /// <c>ExecuteSqlAsync(</c>, y <c>SqlQueryRaw&lt;</c> pasaban sin que el
    /// trinquete las viera. Medido al ampliarlo: de 41 a 42 líneas observadas;
    /// la nueva es el <c>SqlQueryRaw&lt;Guid&gt;</c> de
    /// <c>RelacionEmpresarialRepository</c>, que llevaba en el repositorio sin
    /// pasar por la lista. El control positivo está en
    /// <see cref="El_patron_reconoce_cada_variante_de_sql_crudo"/>.
    /// </para>
    /// </summary>
    private static readonly Regex PatronSospechoso = new(
        @"\.IgnoreQueryFilters\(|\bFromSql(Raw|Interpolated)?\(|\bExecuteSql(Raw|Interpolated)?(Async)?\(|\.SqlQuery(Raw)?<|\bnew\s+NpgsqlCommand\(|\bnew\s+SqlCommand\(|\.CreateCommand\(",
        RegexOptions.Compiled);

    // Congelado desde el escaneo real a 2026-08-14 (Horizonte 2.5). Cada
    // entrada es (ruta relativa desde la raíz del repo con '/', línea exacta
    // recortada de espacios) → número de apariciones permitidas de esa línea
    // exacta en ese archivo. Comentario junto a cada grupo: por qué está
    // justificado, no repite aquí el razonamiento completo que ya vive en el
    // propio archivo.
    private static readonly Dictionary<(string Ruta, string Linea), int> UsosPermitidos = new()
    {
        // Comando manual con identidad de bootstrap: detecta referencias de todos los Tenants propietarios;
        // las escrituras conservan el ámbito explícito de cada Tenant propietario y los interceptores.
        [("src/CaeManager.Infrastructure/FileStorage/ReparacionAdjuntosTemporales.cs", "var filas = await db.Set<T>().IgnoreQueryFilters()")] = 1,
        // ConsultaDeTenant incluye las bajas y repone el Tenant propietario para exportación, Centros de baja y recuento de archivos.
        [("src/CaeManager.Infrastructure/Exportacion/ExportacionCompletaTenant.cs", "contexto.Set<T>().IgnoreQueryFilters().AsNoTracking().Where(e => e.TenantId == tenantId);")] = 1,
        // Unicidad de CIF y razón social incluye bajas; la consulta común repone explícitamente el Tenant propietario.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/EmpresaRepository.cs", "return dbContext.Empresas.IgnoreQueryFilters().AsNoTracking()")] = 1,
        // La guarda de siembra de cada Tenant TEC de la siembra Inbound de Development cuenta también las bajas: con el
        // Tenant propietario explícito en el predicado y dentro de su AmbitoTenantExplicito (la RLS sigue aplicando).
        [("src/CaeManager.Infrastructure/Persistence/Seed/InboundDemoSeeder.cs", "var yaSembrado = await dbContext.Trabajadores.IgnoreQueryFilters().AnyAsync(t => t.TenantId == tec.Id, cancellationToken) || await dbContext.Documentos.IgnoreQueryFilters().AnyAsync(d => d.TenantId == tec.Id, cancellationToken);")] = 1,
        // El índice (TenantId, Dni) incluye a los Trabajadores de la Papelera; la importación los detecta antes de dar de alta
        // y repone explícitamente el Tenant propietario en la misma consulta, sin devolver más que los DNI pedidos.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/TrabajadorRepository.cs", "var enPapelera = await dbContext.Trabajadores.IgnoreQueryFilters().AsNoTracking()")] = 1,
        // El índice (TenantId, NumeroPlaca) incluye a los Vehículos de la papelera; el alta y la edición lo comprueban antes de
        // guardar. Repone explícitamente el Tenant propietario en la misma consulta y solo devuelve los Ids de la Empresa o
        // Subcontrata a la que pertenece el Vehículo.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/VehiculoRepository.cs", "return dbContext.Vehiculos.IgnoreQueryFilters().AsNoTracking()")] = 1,
        // Antes de compensar el PDF de un alta rechazada se pregunta si su Documento consta, también eliminado (conserva su
        // archivo): solo responde sí o no por un Id, y repone explícitamente el Tenant propietario en la misma consulta.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/DocumentoRepository.cs", "|| await dbContext.Documentos.IgnoreQueryFilters().AsNoTracking()")] = 1,
        // Fase D "deshacer al eliminar": el registro borrado (soft-delete)
        // queda fuera del filtro global de tenant/borrado — hay que saltarlo
        // a propósito para poder restaurarlo, con el TenantId comprobado a mano.
        [("src/CaeManager.Application/Clientes/Commands/RestaurarCliente/RestaurarClienteCommand.cs", ".IgnoreQueryFilters()")] = 1,
        [("src/CaeManager.Application/Empresas/Commands/RestaurarEmpresa/RestaurarEmpresaCommand.cs", ".IgnoreQueryFilters()")] = 1,
        [("src/CaeManager.Application/Trabajadores/Commands/RestaurarTrabajador/RestaurarTrabajadorCommand.cs", ".IgnoreQueryFilters()")] = 1,
        // El Proyecto dueño, que puede estar eliminado (EliminarProyecto no arrastra sus Documentos) y del que se lee solo
        // el Cliente empresarial para la Asignación de Cartera, acotado al Tenant actual. El Documento eliminado se lee con
        // DocumentoRepository.ObtenerIncluidoEliminadoActualizadoAsync.
        [("src/CaeManager.Application/Documentos/Commands/RestaurarDocumento/RestaurarDocumentoCommand.cs", ".IgnoreQueryFilters()")] = 1,
        // La titular de un Centro propio, también dada de baja: restaurar el Centro exige decir que su Empresa lo está. Repone el
        // TenantId del Centro en la misma consulta, proyecta solo si está eliminada y RLS sigue aplicando (issue 748).
        [("src/CaeManager.Application/Centros/CentroPropio.cs", "empresas.Empresas.IgnoreQueryFilters()")] = 1,
        // RestaurarCentro y RestaurarDocumento leen bajo el candado de la regla A-1 el Centro o el Documento eliminado, releído
        // si el contexto ya lo rastreaba; reponen el TenantId en la misma consulta y RLS sigue aplicando.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/CentroRepository.cs", "dbContext.Centros.IgnoreQueryFilters().Where(c => c.Id == id && c.TenantId == tenantId), cancellationToken);")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/Repositories/DocumentoRepository.cs", "dbContext.Documentos.IgnoreQueryFilters().Where(d => d.Id == id && d.TenantId == tenantId), cancellationToken);")] = 1,
        // La guarda de historial de «no lo pide» (MarcarAcreditacionNoRequerida, revisión Codex r3 de la PR #2172) lee el
        // Documento sin rastrear, también eliminado, y lo vuelve a leer bajo FOR SHARE dentro de su transacción después de
        // guardar la marca y antes de confirmar (bloquear antes del UPDATE interbloquearía con la corrección del Documento,
        // que EF ordena acreditaciones primero): EF no expresa el bloqueo. Id y TenantId repuestos a mano en las dos; RLS
        // sigue aplicando.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/DocumentoRepository.cs", "dbContext.Documentos.IgnoreQueryFilters().AsNoTracking()")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/Repositories/DocumentoRepository.cs", "var bloqueadas = await dbContext.Database.SqlQuery<Guid>($\"\"\"")] = 1,
        // Reactivar una delegación bloquea su fila con FOR UPDATE antes de decidir por su estado (issue #2232): EF no
        // expresa el bloqueo. Solo por Id, devuelve el Id; la tabla no lleva filtro global de EF y RLS sigue aplicando.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/DelegacionTenantRepository.cs", "var bloqueadas = await dbContext.Database.SqlQuery<Guid>($\"\"\"")] = 1,
        // Procesar un ítem de un lote de generación bloquea la fila del lote con FOR UPDATE antes de decidir si genera: EF no
        // expresa el bloqueo. Solo por Id, devuelve el Id; RLS (ENABLE y FORCE) sigue aplicando, y la relectura del lote pasa
        // por EF con su filtro de Tenant.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/LoteGeneracionDocumentoRepository.cs", "var bloqueados = await dbContext.Database.SqlQuery<Guid>($\"\"\"")] = 1,
        // Resolver una detección de trabajador la bloquea con FOR UPDATE, y a su Documento con FOR SHARE, antes de decidir por su
        // estado: EF no expresa el bloqueo. Solo por Id, devuelve el Id; RLS (ENABLE y FORCE) sigue aplicando a las dos tablas, y
        // la relectura de la detección pasa por EF con su filtro de Tenant.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/DeteccionTrabajadorRepository.cs", "var bloqueadas = await dbContext.Database.SqlQuery<Guid>($\"\"\"")] = 1,
        // B-22: la materialización del veredicto previo bloquea su fila con FOR UPDATE antes de decidir por su estado. Solo
        // por Id, devuelve el Id; RLS (ENABLE y FORCE) sigue aplicando, y la relectura de la entidad pasa por EF con su filtro.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/VeredictoInboundRepository.cs", "var bloqueadas = await dbContext.Database.SqlQuery<Guid>($\"\"\"")] = 1,
        // B-23. Solo consulta privilegios del rol actual antes de abrir un original para decidir. Sin datos de Tenant.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/RevalidacionInboundRepository.cs", "if (!await db.Database.SqlQuery<bool>($\"\"\"")] = 1,
        // Excluye los ajustes concurrentes durante el cotejo del nivel efectivo. Se conserva RLS.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/RevalidacionInboundRepository.cs", "var bloqueados = await db.Database.SqlQuery<Guid>($\"\"\"")] = 1,
        // B-23. Serializa la edición con altas y cambios de los contratos de la previa autorizada.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/RevalidacionInboundRepository.cs", "var permiso = await db.Database.SqlQuery<bool>($\"\"\"")] = 1,
        // El alta propia retiene además las evidencias del lote. Cada rama se comprueba abajo.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/RevalidacionInboundRepository.cs", "var filas = await db.Database.SqlQuery<Guid>(evidencias switch")] = 1,
        // Emitir una cartera y su fila heredada bloquea con FOR SHARE las DelegacionesTenant del par antes de decidir por
        // el amparo de origen (ronda 2 de Codex en la PR #2253): EF no expresa el bloqueo. Solo por el par y el propósito;
        // la tabla no lleva filtro global de EF y RLS sigue aplicando.
        // B053 retiene las Asignaciones de Operación y de Cartera Inbound del Tenant propietario.
        [("src/CaeManager.Infrastructure/Operaciones/CatalogoIncorporacionCartera.cs", "await dbContext.Database.SqlQuery<Guid>(bloqueo switch")] = 1,
        [("src/CaeManager.Application/Subcontratas/Commands/RestaurarSubcontrata/RestaurarSubcontrataCommand.cs", ".IgnoreQueryFilters()")] = 1,
        // Antes de borrar la copia de un adjunto comprueba que no haya fila con el Id reservado, tampoco entre las eliminadas,
        // que son restaurables y conservan su archivo. Solo Id y Tenant actual explícito; RLS sigue aplicando.
        [("src/CaeManager.Application/Comunicaciones/Commands/ActualizarDocumentoDesdeAdjunto/ActualizarDocumentoDesdeAdjuntoCommand.cs", ".IgnoreQueryFilters()")] = 1,
        [("src/CaeManager.Application/Subcontratas/Commands/RestaurarVerificacionExterna/RestaurarVerificacionExternaSubcontrataCommand.cs", ".IgnoreQueryFilters()")] = 1,
        [("src/CaeManager.Application/Vehiculos/Commands/RestaurarVehiculo/RestaurarVehiculoCommand.cs", ".IgnoreQueryFilters()")] = 1,
        [("src/CaeManager.Application/Proyectos/Commands/RestaurarProyecto/RestaurarProyectoCommand.cs", ".IgnoreQueryFilters()")] = 1,
        [("src/CaeManager.Application/Gestiones/Commands/RestaurarGestion/RestaurarGestionCommand.cs", ".IgnoreQueryFilters()")] = 1,

        // ObtenerAuditoriaQuery (H1, defecto de Codex 2026-09-11): mismo
        // motivo que los cinco Restaurar*Command de arriba — PuedeRestaurar
        // necesita saber si Cliente/Empresa/Centro/Trabajador/Documento
        // SIGUEN eliminados hoy, no solo lo que dijo el JSON histórico en su
        // momento, y el filtro global excluiría justo esas filas eliminadas.
        // Cuatro apariciones: una por tabla consultada en lote (Empresas
        // cubre tanto "Cliente" como "Empresa"; Centros; Trabajadores;
        // Documentos), siempre con el TenantId comprobado a mano.
        [("src/CaeManager.Application/Auditoria/Queries/ObtenerAuditoriaQuery.cs", ".IgnoreQueryFilters()")] = 7,

        // Retención (purga de datos vencidos): tiene que alcanzar también los
        // registros ya borrados lógicamente, así que el filtro global se
        // salta a propósito con el TenantId explícito. Dos apariciones en
        // cada archivo: una para Documentos y otra para Trabajadores.
        [("src/CaeManager.Application/Retencion/EjecucionPurgaService.cs", ".IgnoreQueryFilters()")] = 2,
        [("src/CaeManager.Application/Retencion/DeteccionPurgaService.cs", ".IgnoreQueryFilters()")] = 2,
        // El cese del Trabajador también cuenta si está en la papelera o ya se anonimizó: el criterio de Documentos lo lee
        // sin el filtro global y con el TenantId explícito, en la detección y en la ejecución.
        [("src/CaeManager.Application/Retencion/EjecucionPurgaService.cs", "trabajadoresContext.Trabajadores.IgnoreQueryFilters().Where(t => t.TenantId == tenantId),")] = 1,
        [("src/CaeManager.Application/Retencion/DeteccionPurgaService.cs", "trabajadoresContext.Trabajadores.IgnoreQueryFilters().Where(t => t.TenantId == tenantId),")] = 1,

        // Cuadro de dirección: activos a fecha de corte, altas y bajas del mes de
        // Trabajadores y Centros, y los Documentos gestionados en el mes (actividad),
        // necesitan las filas ya eliminadas (una baja ES la
        // eliminación). Tres apariciones, una por tabla, más dos para las altas del
        // mes que cuentan aunque luego se eliminaran (Obras nuevas y Centros nuevos
        // por Cliente empresarial), cada una seguida de la comparación del TenantId
        // con el Tenant del ámbito (falla cerrado sin él).
        [("src/CaeManager.Application/Dashboard/Queries/MedicionMensualCuadroDireccion.cs", ".IgnoreQueryFilters()")] = 2,
        // Altas de Centros y Obras nuevas también cuentan las eliminadas después; el Where() compara el TenantId del ámbito.
        [("src/CaeManager.Application/Dashboard/Queries/MedicionMensualCuadroDireccion.cs", "centrosContext.Centros.IgnoreQueryFilters().Where(c => c.TenantId == tenantId);")] = 1,
        [("src/CaeManager.Application/Dashboard/Queries/MedicionMensualCuadroDireccion.cs", "proyectosContext?.Proyectos.IgnoreQueryFilters().Where(p => p.TenantId == tenantId && p.Tipo == CaeManager.Domain.Proyectos.TipoProyecto.Obra);")] = 1,

        // Trabajadores extranjeros del mes (exportación del Cuadro de dirección, decisión de Chris del
        // 2026-10-20): la Visita del mes se gestionó aunque después se eliminaran su Trabajador, su Centro o
        // las Empresas que nombra, y se cobra igual. Tres apariciones (Trabajadores, Centros, Empresas), cada
        // una seguida de la comparación del TenantId con el Tenant del ámbito (falla cerrado sin él). La
        // Visita eliminada sigue fuera: su filtro global no se quita.
        [("src/CaeManager.Application/Dashboard/Queries/ObtenerExtranjerosDelMesQuery.cs", ".IgnoreQueryFilters()")] = 3,

        // Incidencias de Centros eliminados: siguen en el listado y su exportación para quien alcanza el Tenant entero, marcadas.
        // Una línea por tabla, cada una con el TenantId repuesto y el borrado lógico donde toca; RLS sigue aplicando.
        [("src/CaeManager.Application/Incidencias/AlcanceDeIncidencias.cs", "? (incidencias.Incidencias.IgnoreQueryFilters().Where(i => i.TenantId == tenantId && !i.EstaEliminado),")] = 1,
        [("src/CaeManager.Application/Incidencias/AlcanceDeIncidencias.cs", "centros.Centros.IgnoreQueryFilters().Where(c => c.TenantId == tenantId))")] = 1,
        [("src/CaeManager.Application/Incidencias/AlcanceDeIncidencias.cs", "? trabajadores.Trabajadores.IgnoreQueryFilters().Where(t => t.TenantId == tenantId && !t.EstaEliminado)")] = 1,

        // Bandeja de Comunicaciones (D-6 b, R-3a): la exclusión de hilos de una conexión eliminada, con la que el
        // detalle falla cerrado (ConexionIntegracionVisibleAsync). Sentencia aparte de solo Ids, seguida de la comparación
        // del TenantId con el Tenant actual; solo puede estrechar la lista.
        [("src/CaeManager.Application/Comunicaciones/ConversacionesVisibles.cs", ".IgnoreQueryFilters()")] = 1,

        // Resolución del Tenant de un webhook entrante (Graph/WhatsApp, S-C-5): en ese punto no hay Tenant en el
        // contexto, que es justo lo que se calcula, y bajo FORCE RLS IgnoreQueryFilters() no veía ninguna fila.
        // Las funciones SECURITY DEFINER devuelven solo el Tenant propietario (la de Graph, NULL si la conexión
        // está en dos Tenants, en vez de elegir uno); la suscripción y la línea se leen después bajo RLS.
        [("src/CaeManager.Infrastructure/Integraciones/WebhookTenantResolver.cs",
            """.SqlQuery<Guid?>($"SELECT app_tenant_de_webhook_graph({conexionIntegracionId}) AS \"Value\"")""")] = 1,
        [("src/CaeManager.Infrastructure/Integraciones/WebhookWhatsAppTenantResolver.cs",
            """.SqlQuery<Guid?>($"SELECT app_tenant_de_webhook_whatsapp({phoneNumberId}) AS \"Value\"")""")] = 1,

        // Autenticación de API Key: el tenant lo determina la propia clave que
        // se está validando, así que no puede depender del filtro global de
        // tenant (que todavía no se puede fijar sin haber leído la clave).
        //
        // Hasta 2026-09-21 esto era un .IgnoreQueryFilters() sobre ClavesApi, y
        // era insuficiente: quitaba el filtro de EF pero no la política RLS de
        // la tabla, así que bajo cae_app_runtime —el rol del tráfico— la
        // consulta devolvía cero filas y /api/v1 respondía 401 a toda clave.
        // Ahora el único dato que se lee sin tenant es el TenantId, por una
        // función SECURITY DEFINER acotada (migración
        // 20260921155801_ResolucionDeClaveApiBajoRls); la fila entera se lee
        // después por EF, ya dentro del AmbitoTenantExplicito de ese tenant y
        // por tanto CON filtro global y CON política. El valor va parametrizado
        // por EF, no concatenado.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/ClaveApiRepository.cs",
            """.SqlQuery<Guid?>($"SELECT app_tenant_de_clave_api({hashClave}) AS \"Value\"")""")] = 1,
        // Mismo patrón para la Clave de Integración del Tenant: app_tenant_de_clave_integracion.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/ClaveIntegracionTenantRepository.cs",
            """.SqlQuery<Guid?>($"SELECT app_tenant_de_clave_integracion({hashClave}) AS \"Value\"")""")] = 1,

        // Rastro agregado de la API v1: suma atómica con ON CONFLICT, bajo RLS.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/RastroUsoApi.cs",
            "dbContext.Database.ExecuteSqlAsync($\"\"\"")] = 1,
        // Anota la clave de un archivo que se va a escribir, con la hora de la base y sin arrastrar lo que el contexto tenga
        // a medias. Un INSERT en ArchivosPendientesDeReferencia con TenantId parametrizado, bajo su RLS.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/RegistroArchivosPendientes.cs",
            "dbContext.Database.ExecuteSqlAsync($\"\"\"")] = 1,
        // Reserva del acuse automático por buzón: ON CONFLICT atómico confirmado antes de enviar, bajo RLS.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/ConversacionRepository.cs",
            "return await dbContext.Database.ExecuteSqlAsync($\"\"\"")] = 1,

        // Encargo de administración pleno (decisión del 2026-10-15): si el Tenant propietario
        // tiene Administrador propio (activo o pendiente de activar) se pregunta a la función SECURITY DEFINER
        // app_tenant_tiene_administrador_propio (migración 20261015180535), que devuelve solo un
        // booleano; leer AspNetUsers por EF fallaría abierto si la RLS ocultara las cuentas del
        // propietario a quien opera desde el Operador CAE. Parámetro por EF.
        [("src/CaeManager.Infrastructure/Autorizacion/TenantConAdministradorPropioEnBase.cs",
            """.SqlQuery<bool?>($"SELECT app_tenant_tiene_administrador_propio({tenantId}) AS \"Value\"")""")] = 1,

        // M-36: el Actor de Plataforma TALVEG que pide --exportar-tenant. Plano de plataforma que RLS oculta, como debe,
        // bajo el ámbito del Tenant exportado; la función SECURITY DEFINER comprueba cuenta y concesión. Correo y Tenant,
        // parametrizados por EF.
        [("src/CaeManager.Infrastructure/Exportacion/ExportacionCompletaTenant.cs",
            """var cuentas = await contexto.Database.SqlQuery<Guid>($"SELECT cuenta_id AS \"Value\" FROM app_actor_plataforma_que_exporta({normalizado}, {tenantId})").ToListAsync(cancellationToken);""")] = 1,

        // B-30. FOR SHARE sobre el requisito y la plantilla activa del Centro impide cambiar la versión
        // durante la publicación. RLS, Tenant firmado y bajas explícitas. Tras la espera se relee la cartera.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/PublicacionesFormularioCentro.cs",
            "var bloqueadas = await db.Database.SqlQuery<Guid>($\"\"\"")] = 1,

        // Lectura entre Tenants de Inbound M1 (PR 3): las tres funciones SECURITY DEFINER app_inbound_* de la migración
        // AnadeLecturaInboundEntreTenants. Los Documentos son del Tenant de la Empresa contratista y RLS los oculta, como
        // debe, a la conexión del Tenant lector; la función comprueba el contrato y la autorización con el Tenant y el
        // usuario del contexto firmado, y deja la traza. Solo los identificadores del contrato y del Documento, parametrizados por EF.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorDocumentosInboundEnBase.cs",
            """var fila = await dbContext.Database.SqlQuery<FilaAutorizacion>($"SELECT * FROM app_inbound_autorizacion_del_contrato({contratoAccesoId})").ToListAsync(cancellationToken);""")] = 1,
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorDocumentosInboundEnBase.cs",
            """var filas = await dbContext.Database.SqlQuery<FilaDocumento>($"SELECT * FROM app_inbound_documentos_autorizados_v2({contratoAccesoId})").ToListAsync(cancellationToken);""")] = 1,
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorDocumentosInboundEnBase.cs",
            """var fila = await dbContext.Database.SqlQuery<FilaArchivo>($"SELECT * FROM app_inbound_archivo_autorizado({contratoAccesoId}, {documentoId})").ToListAsync(cancellationToken);""")] = 1,
        // B-26. La función reutiliza una sola apertura X-1 y su traza. El registro no devuelve la muestra.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/RegistroSombraInbound.cs",
            "await dbContext.Database.ExecuteSqlAsync($\"\"\"")] = 1,
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorDocumentosInboundEnBase.cs",
            """var fila = await dbContext.Database.SqlQuery<FilaSombra>($"SELECT * FROM public.app_inbound_apertura_sombra({contratoAccesoId}, {documentoId})").ToListAsync(cancellationToken);""")] = 1,
        // El veredicto bloquea el Documento original autorizado. Los dos identificadores y la referencia van parametrizados.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/SerializacionFechasDocumentoOriginal.cs",
            """var filas = await dbContext.Database.SqlQuery<FechasDocumentoOriginalBloqueado>($"SELECT * FROM public.app_inbound_bloquear_fechas_documento({contratoAccesoId}, {documentoId}, {referencia})").ToListAsync(dentro);""")] = 1,
        // El mismo bloqueo, autorizado por la función anterior, cuando el original es un certificado de aptitud.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/SerializacionFechasDocumentoOriginal.cs",
            """var certificados = await dbContext.Database.SqlQuery<FechasDocumentoOriginalBloqueado>($"SELECT * FROM public.app_inbound_bloquear_certificado_aptitud({contratoAccesoId}, {documentoId}, {referencia})").ToListAsync(dentro);""")] = 1,

        // IN-43b (revisión Codex de la #383, media 3): cerrojo de DeclararPerfilTrabajadorCommand por Tenant propietario y
        // Trabajador, como CandadoEmpresaPropia. Con la clave parametrizada del Tenant propietario y del Trabajador, el SQL
        // toma pg_advisory_xact_lock y después FOR SHARE sobre el Trabajador disponible, en el orden de la purga. El día se lee
        // de clock_timestamp() en Europe/Madrid, el reloj del disparador TR_PerfilesTrabajador_VersionEmpezadaNoCambia.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/PerfilTrabajadorRepository.cs", "await dbContext.Database.ExecuteSqlAsync(")] = 1,
        [("src/CaeManager.Infrastructure/Inbound/Persistence/PerfilTrabajadorRepository.cs", ".SqlQuery<DateOnly?>(")] = 1,

        // Primer acceso de la Empresa contratista: pone en fila, por Tenant, autorizar y continuar sin autorizar, que escriben en
        // tablas distintas. Solo toma pg_advisory_xact_lock con la clave parametrizada; no toca filas.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/ConsentimientoLecturaRepository.cs", "await dbContext.Database.ExecuteSqlAsync(")] = 1,


        // El día de negocio de la transacción activa, al proponer en el panel o confirmar la revocación de un carné por fin de
        // la relación, con la misma expresión que las funciones de asignaciones: se compara con el de la aplicación. No lee
        // ninguna tabla ni dato de un Tenant.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/CredencialAccesoRepository.cs",
            """: dbContext.Database.SqlQuery<DateOnly>($"SELECT (now() AT TIME ZONE 'Europe/Madrid')::date AS \"Value\"")""")] = 1,

        // B-31.4: hora de PostgreSQL, la misma que gobierna la caducidad de las reservas de avisos internos en su disparador.
        // No lee ninguna tabla ni dato de un Tenant.
        [("src/CaeManager.Infrastructure/Inbound/Caducidades/EjecutorAvisosInternosInbound.cs",
            """db.Database.SqlQuery<DateTime>($"SELECT statement_timestamp() AS \"Value\"").SingleAsync(ct);""")] = 1,

        // Cotejo de CIF del alta de una Empresa contratista (B-07b): app_inbound_empresa_por_cif(p_cif) de la migración
        // AnadeCotejoCifInbound. La Empresa propia del Tenant TEC es de otro Tenant y RLS la oculta, como debe, a la conexión
        // del Tenant TCE; la función toma el Tenant TCE y el Usuario del contexto firmado, exige la línea Inbound vigente,
        // cuenta los límites, deja la traza y solo devuelve razón social y CIF. El CIF normalizado va parametrizado por EF.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/CotejoCifInboundEnBase.cs",
            """filas = await dbContext.Database.SqlQuery<FilaCotejo>($"SELECT * FROM app_inbound_empresa_por_cif({cifNormalizado})").ToListAsync(cancellationToken);""")] = 1,

        // El adaptador bloquea con FOR SHARE la Empresa contratista del propio Tenant bajo RLS y compara su CIF con el CIF
        // confirmado. Solo si coinciden llama a app_inbound_vincular_contrato_por_cif para vincular el contrato de acceso
        // con el Tenant TEC (DN-1 (b)). EF parametriza el identificador del contrato, su Version y el CIF confirmado.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/VinculoContratoPorCifEnBase.cs",
            ".SqlQuery<string>($\"\"\"")] = 1,

        // Predicado del atajo «como en el contrato más reciente» (DN-1 (a)): app_inbound_tenant_tec_elegible_para_contrato de la
        // migración AnadeVinculoContratoPorCifInbound. El estado del Tenant TEC es de otro Tenant y RLS lo oculta, como debe; la
        // función toma el Tenant TCE del contexto firmado y solo devuelve un booleano. El contrato de referencia va parametrizado por EF.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/TenantTecDeReferenciaElegibleEnBase.cs",
            """.SqlQuery<bool>($"SELECT app_inbound_tenant_tec_elegible_para_contrato({contratoReferenciaId}) AS \"Value\"")""")] = 1,

        // X-7. Página de copias del Tenant TEC, con RLS, contrato, requisito y vigencia de todos los integrantes.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/DevolucionesFormularioCentroTec.cs",
            ".SqlQuery<FilaCopia>($\"\"\"")] = 1,

        // X-7. Estado de la copia propia con vínculo vigente y aplicabilidad para cada asignación.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/DevolucionesFormularioCentroTec.cs",
            """.SqlQuery<bool>($"SELECT \"EdicionAnterior\" AS \"Value\" FROM public.app_inbound_tec_copia_devolvible({generacionId})");""")] = 1,

        // X-7. La referencia y sus cajas proceden de una sola edición activa ya visible en el catálogo del contrato.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorArchivoFormularioCentroTecEnBase.cs",
            """.SqlQuery<Fila>($"SELECT * FROM public.app_inbound_tec_formulario({contratoId}, {publicacionId}, {idioma})")""")] = 1,

        // X-7. Solo idiomas e identificadores de publicaciones vigentes para niveles visibles en X-2.
        // El contrato se parametriza y el Tenant TEC se obtiene de la sesión firmada.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorFormulariosCentroTecEnBase.cs",
            """.SqlQuery<Fila>($"SELECT * FROM public.app_inbound_tec_idiomas_formulario({contratoId})")""")] = 1,

        // Lectura inversa X-2 de Inbound con la Asignación de Perfil de LeePerfilAsignadoYRetirada.
        // Los requisitos son del Tenant TCE y RLS los oculta, como debe, a la conexión del
        // Tenant TEC; la función SECURITY DEFINER toma el Tenant TEC del contexto firmado y solo devuelve los de contratos de
        // acceso Activos y vinculados con la línea Inbound vigente del Tenant TCE (D10). Sin parámetros.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorRequerimientosTecEnBase.cs",
            """.SqlQuery<FilaRequisito>($"SELECT r.*, r.\"ContratoAccesoId\" IN (SELECT s.\"ContratoAccesoId\" FROM app_inbound_tec_estado_centros() s WHERE s.\"CentroEliminado\") AS \"CentroEliminado\" FROM app_inbound_tec_requerimientos_perfil() r")""")] = 1,

        // Qué documentos propios no recibe cada contrato de X-2 porque se hicieron para otro. El Tenant TEC sale del
        // contexto firmado y solo vuelven identificadores que ya ve: ni la identificación fiscal comparada ni el motivo.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorRequerimientosTecEnBase.cs",
            """.SqlQuery<FilaParaOtro>($"SELECT * FROM app_inbound_tec_documentos_para_otro()")""")] = 1,

        // Señal sin datos X-3 (B-12): app_inbound_senalar(p_tipo, p_id) de la migración AnadeSenalesInbound. La señal es del
        // Tenant TCE y el runtime no tiene INSERT sobre SenalesInbound; la función SECURITY DEFINER toma el Tenant TEC del
        // contexto firmado y calcula los Tenants TCE con la condición de X-1. El tipo (una constante: DocumentoSubido o, desde
        // IN-43b, PerfilTrabajadorCambiado) y el id del Documento o del Trabajador, parametrizados por EF.
        [("src/CaeManager.Infrastructure/Inbound/Senales/SenalizadorInboundEnBase.cs",
            """dbContext.Database.ExecuteSqlAsync($"SELECT app_inbound_senalar({tipo}, {objetoId})", cancellationToken);""")] = 1,

        // #184, RecuperaSenalesInbound: solo el id del evento parametrizado. El contexto firmado de Sistema fija el
        // Tenant TEC, el evento pendiente fija el Documento y X-1 decide a qué Tenants TCE se puede avisar ahora.
        [("src/CaeManager.Infrastructure/Inbound/Senales/SenalizadorInboundEnBase.cs",
            """dbContext.Database.ExecuteSqlAsync($"SELECT public.app_inbound_recuperar_senal({eventoId})", cancellationToken);""")] = 1,

        // Lectura inversa X-2 de la demo Inbound (P0b): app_inbound_tec_veredictos_v2(), vigente desde LecturaVeredictosTecPorAsignacion.
        // Las evidencias son del Tenant TCE y RLS las oculta, como debe, a la conexión del Tenant TEC; la función toma el Tenant
        // TEC del contexto firmado, exige el gate D10 con la participación vigente y, para un Trabajador, la asignación
        // Confirmada (C4), y no devuelve ninguna identidad de Gestor CAE. Sin parámetros.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorVeredictosTecEnBase.cs",
            """var filas = await dbContext.Database.SqlQuery<FilaVeredicto>($"SELECT * FROM app_inbound_tec_veredictos_v2()").ToListAsync(cancellationToken);""")] = 1,

        // Proyección de tres identificadores de asignaciones individuales: app_inbound_tce_asignaciones_confirmadas() de la
        // migración AnadeAsignacionConfirmadaParaTce. Las asignaciones son del Tenant TEC y RLS las oculta al Tenant TCE; la
        // función toma el Tenant TCE del contexto firmado y exige el contrato de acceso en curso, la participación vigente del
        // Tenant TEC y la línea Inbound vigente. Cada rama interpola parámetros (FormattableString). En lote, cada
        // Tenant de origen conserva sus contratos visibles. La emisión con bloqueo solo usa la consulta individual.
        [("src/CaeManager.Infrastructure/Persistence/CaeManagerDbContext.AsignacionesConfirmadas.cs",
            "var filas = Database.SqlQuery<AsignacionIndividualConfirmada>(lote switch")] = 1,

        // Segunda parte de la misma lectura: de los contratos que devolvió la función, los que conservan de alta la Empresa contratista
        // y las que la subcontratan. Solo resta contratos, nunca añade. Es recursiva sobre la participación padre y necesita ver la
        // Empresa dada de baja, que el filtro global oculta. Lee tablas del Tenant TCE bajo la RLS del contexto firmado y cada salto
        // y cada unión llevan el TenantId de la fila de partida. Devuelve el índice del par de Tenant y contrato.
        [("src/CaeManager.Infrastructure/Persistence/CaeManagerDbContext.AsignacionesConfirmadas.cs",
            "(await Database.SqlQuery<int>($\"\"\"")] = 1,

        // Cerrojo de la pareja contrato de acceso y Trabajador: exclusivo en la retirada de la asignación (Tenant TEC) y
        // compartido en la emisión y la regeneración de la credencial de acceso (Tenant TCE), que no puede bloquear con
        // FOR SHARE una fila que la RLS le oculta. Mismo régimen que el candado de cartera y el de Empresa propia: solo toma
        // pg_advisory_xact_lock o su variante compartida, no lee ni escribe filas, la clave va interpolada como parámetro y
        // los dos llamadores exigen una transacción abierta antes de tomarlo.
        [("src/CaeManager.Infrastructure/Persistence/CaeManagerDbContext.AsignacionesConfirmadas.cs",
            """? Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock_shared(hashtextextended({clave}, 0))", cancellationToken)""")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/CaeManagerDbContext.AsignacionesConfirmadas.cs",
            """: Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))", cancellationToken);""")] = 1,

        // Carné del Trabajador (AF-04): app_inbound_tec_credenciales() de la migración AnadeLecturaCredencialesTec. Las
        // credenciales son del Tenant TCE y RLS las oculta a la conexión del Tenant TEC; la función toma el Tenant TEC del
        // contexto firmado, exige el gate D10 y no devuelve ninguna identidad de persona del Tenant TCE ni el motivo de la revocación. Sin
        // parámetros. El predicado exterior excluye transacciones cuyo día de vigencia difiere del día de lectura.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorCredencialesTecEnBase.cs",
            """"var filas = await dbContext.Database.SqlQuery<FilaCredencial>($"""SELECT * FROM public.app_inbound_tec_credenciales() f WHERE (f."FechaDatosUtc" AT TIME ZONE 'Europe/Madrid')::date = (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date""").ToListAsync(cancellationToken);"""")] = 1,

        // Mis ingresos (AF-15): app_inbound_tec_ingresos(p_desde, p_hasta) de la migración AnadeLecturaIngresosTec. La
        // bitácora es del Tenant TCE y RLS la oculta a la conexión del Tenant TEC; la función toma el Tenant TEC del contexto
        // firmado, exige el gate D10 y no devuelve quién registró, ni el punto de acceso, ni el veredicto. Los dos parámetros
        // son solo el rango de fechas y van interpolados como parámetros de la consulta, no como texto.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorIngresosTecEnBase.cs",
            """var filas = await dbContext.Database.SqlQuery<FilaIngreso>($"SELECT * FROM app_inbound_tec_ingresos({desde}, {hasta})").ToListAsync(cancellationToken);""")] = 1,

        // B-29, PR 2: las tres funciones SECURITY DEFINER de la Información del Centro (AnadeInformacionCentroConAcuse). Documentos,
        // versiones y acuses son del Tenant TCE y RLS los oculta a la conexión del Tenant TEC; las funciones toman el Tenant TEC, el
        // usuario y el Tenant de origen del contexto firmado y exigen la lectura efectiva de hoy en un contrato de acceso del Centro.
        // Solo la versión y el firmante van interpolados como parámetros de la consulta, no como texto.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorInformacionCentroTecEnBase.cs",
            """.SqlQuery<FilaInformacion>($"SELECT * FROM app_inbound_tec_informacion_centro()")""")] = 1,
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorInformacionCentroTecEnBase.cs",
            """.SqlQuery<FilaArchivo>($"SELECT * FROM app_inbound_tec_archivo_informacion_centro({versionId})")""")] = 1,
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorInformacionCentroTecEnBase.cs",
            """.SqlQuery<Guid>($"SELECT app_inbound_tec_acusar_informacion_centro({versionId}, {firmanteNombre}, {firmanteCargo}) AS \"Value\"")""")] = 1,

        // Las dos lecturas marcan el contrato con el Centro de baja por app_inbound_tec_estado_centros(), sin parámetros.
        // Quién lee mis documentos (B-09b): app_inbound_tec_contratos_vinculados() de la migración
        // AnadeAsignacionYCorteLecturaInbound. Los contratos de acceso son de los Tenants TCE y RLS los oculta a la conexión
        // del Tenant TEC; la función toma el Tenant TEC del contexto firmado, exige la guardia de rol y de contexto y no
        // devuelve ningún dato de Trabajadores ni de documentos del Tenant TCE. Sin parámetros.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorContratosVinculadosTecEnBase.cs",
            """var filas = await dbContext.Database.SqlQuery<FilaContratoVinculado>($"SELECT v.*, v.\"ContratoAccesoId\" IN (SELECT s.\"ContratoAccesoId\" FROM app_inbound_tec_estado_centros() s WHERE s.\"CentroEliminado\") AS \"CentroEliminado\" FROM app_inbound_tec_contratos_vinculados() v").ToListAsync(cancellationToken);""")] = 1,

        // Quién lee mis documentos con el criterio de la lectura efectiva (hallazgo 11): app_inbound_tec_participacion_vigente()
        // de la migración AnadeParticipacionVigenteContratosTec. Las Participaciones son de los Tenants TCE y RLS las oculta a
        // la conexión del Tenant TEC; la función toma el Tenant TEC del contexto firmado, exige la guardia de rol y de contexto
        // y solo devuelve el id de cada contrato vinculado y si hoy da lectura. Sin parámetros.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorContratosVinculadosTecEnBase.cs",
            """var filas = await dbContext.Database.SqlQuery<FilaParticipacionVigente>($"SELECT * FROM app_inbound_tec_participacion_vigente()").ToListAsync(cancellationToken);""")] = 1,

        // Asignar Trabajadores del Tenant TEC (revisión Codex de la PR #483, hallazgo 1): app_inbound_tec_participacion_asignable(p_contrato)
        // de la migración AnadeParticipacionAsignableContratosTec. Contratos y Participaciones son de los Tenants TCE y RLS los
        // oculta a la conexión del Tenant TEC; la función toma el Tenant TEC del contexto firmado, exige la guardia de rol y de
        // contexto y solo devuelve el id del contrato pedido si está vinculado y admite asignaciones. El id va parametrizado
        // (interpolación de SqlQuery) y solo filtra.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorContratosVinculadosTecEnBase.cs",
            """var filas = await dbContext.Database.SqlQuery<Guid>($"SELECT \"ContratoAccesoId\" AS \"Value\" FROM app_inbound_tec_participacion_asignable({contratoAccesoId})").ToListAsync(cancellationToken);""")] = 1,

        // Límites de Trabajadores del contrato al asignar: app_inbound_tec_limites_superados(p_contrato, p_trabajadores) de la
        // migración AnadeContratoGeneralYLimites. El contrato es del Tenant TCE y RLS lo oculta a la conexión del Tenant TEC; la
        // función toma el Tenant TEC del contexto firmado, exige la guardia de rol y de contexto y solo devuelve los límites que se
        // superarían en un contrato vinculado a ese Tenant. Los dos parámetros van interpolados como parámetros de la consulta.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorContratosVinculadosTecEnBase.cs",
            """return await dbContext.Database.SqlQuery<LimiteTrabajadoresSuperado>($"SELECT * FROM app_inbound_tec_limites_superados({contratoAccesoId}, {trabajadores})").ToListAsync(cancellationToken);""")] = 1,

        // Aceptar o rechazar un contrato de acceso Pendiente de confirmar (B-09b, PR 2): app_inbound_tec_decidir_contrato de
        // la misma migración. El contrato es del Tenant TCE y RLS lo oculta a la conexión del Tenant TEC; la función toma el
        // Tenant TEC y el usuario del contexto firmado, exige Administrador con cuenta del propio Tenant TEC (42501 si no) y
        // la línea Inbound vigente del Tenant TCE, y solo cambia Pendiente de confirmar a Activo o Rechazado. Los dos
        // parámetros (el contrato y la decisión) van interpolados como parámetros de la consulta, no como texto.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/DecisorContratoAccesoTecEnBase.cs",
            """var filas = await dbContext.Database.SqlQuery<string?>($"SELECT app_inbound_tec_decidir_contrato({contratoAccesoId}, {aceptar}) AS \"Value\"").ToListAsync(cancellationToken);""")] = 1,

        // Confirmar o rechazar una asignación de un Trabajador del Tenant TEC (asignaciones confirmables, PR 2):
        // app_inbound_tce_decidir_asignacion de AnadeDecisionAsignacionesTce. La asignación es del Tenant TEC y RLS la oculta a
        // la conexión del Tenant TCE; la función toma el Tenant TCE del contexto firmado, exige la línea Inbound (42501 si no),
        // bloquea el contrato, exige que la asignación sea de ese contrato del Tenant del contexto y cuenta el cupo, y solo
        // devuelve un texto enumerado. Los tres parámetros van interpolados como parámetros de la consulta, no como texto; el cuarto,
        // superar el límite, es un literal a falso: la función ya no lo admite (AnadeContratoGeneralYLimites).
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/DecisorAsignacionTrabajadorTceEnBase.cs",
            """var filas = await dbContext.Database.SqlQuery<string>($"SELECT app_inbound_tce_decidir_asignacion({contratoAccesoId}, {asignacionId}, {confirmar}, false) AS \"Value\"").ToListAsync(cancellationToken);""")] = 1,

        // Leer las asignaciones de Trabajadores del Tenant TEC a un contrato del Tenant TCE (asignaciones confirmables, D2 y
        // D7): app_inbound_tce_asignaciones_del_contrato de AnadeAsignacionesDelContratoParaTce. Asignación y Trabajador son
        // del Tenant TEC y RLS los oculta a la conexión del Tenant TCE; la función toma el Tenant TCE del contexto firmado,
        // exige el gate C1 a C3 del contrato y solo da el DNI de una asignación Confirmada. Desde la traza confirmada (PR 2,
        // AnadeLecturaAsignacionesConTestigo) son dos llamadas: la reserva (app_inbound_reservar_lectura, que solo devuelve el
        // testigo) y la v2, que solo entrega filas contra una reserva confirmada del mismo actor y contrato. El contrato y el
        // testigo van interpolados como parámetros de la consulta, no como texto; el tipo es un literal.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorAsignacionesContratoTceEnBase.cs",
            """var testigo = (await dbContext.Database.SqlQuery<Guid?>($"SELECT public.app_inbound_reservar_lectura('Asignaciones', {contratoAccesoId}, NULL) AS \"Value\"").ToListAsync(cancellationToken)).Single();""")] = 1,
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorAsignacionesContratoTceEnBase.cs",
            """var filas = await dbContext.Database.SqlQuery<FilaAsignacion>($"SELECT * FROM public.app_inbound_tce_asignaciones_del_contrato_v2({contratoAccesoId}, {reserva})").ToListAsync(cancellationToken);""")] = 1,

        // Dar de alta y corregir Trabajadores del Tenant TEC desde el Tenant TCE, y leer los que puede corregir (paso 5, Chris,
        // 2026-12-24): funciones de EscrituraTrabajadoresPorTce. El Trabajador es del Tenant TEC y RLS lo oculta a la conexión del
        // Tenant TCE; las funciones toman el Tenant TCE y el usuario del contexto firmado, exigen contrato, autorización de lectura
        // y relación con el Trabajador, y registran en los dos Tenants. Todos los valores van interpolados como parámetros de la
        // consulta, no como texto; la lectura reserva antes su traza, como la de asignaciones.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/EscritorTrabajadoresContratistasEnBase.cs",
            """return LeerAsync(dbContext.Database.SqlQuery<FilaEscritura>($"SELECT resultado AS \"Resultado\", destinos_pendientes AS \"DestinosPendientes\" FROM public.app_inbound_tce_alta_trabajador({contratoAccesoId}, {trabajadorId}, {datos.Nombre}, {datos.Apellidos}, {datos.Dni}, {datos.Puesto}::text, {tipo}, {contratos}, {asignaciones}, {nombreVia}, {via.Id}::uuid)"), cancellationToken);""")] = 1,
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/EscritorTrabajadoresContratistasEnBase.cs",
            """return LeerAsync(dbContext.Database.SqlQuery<FilaEscritura>($"SELECT resultado AS \"Resultado\", destinos_pendientes AS \"DestinosPendientes\" FROM public.app_inbound_tce_corregir_trabajador({contratoAccesoId}, {trabajadorId}, {version}, {datos.Nombre}, {datos.Apellidos}, {datos.Dni}, {datos.Puesto}::text, {contratos}, {asignaciones}, {nombreVia}, {via.Id}::uuid)"), cancellationToken);""")] = 1,
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorTrabajadoresContratistasEnBase.cs",
            """var testigo = (await dbContext.Database.SqlQuery<Guid?>($"SELECT public.app_inbound_reservar_lectura('Asignaciones', {contratoAccesoId}, NULL) AS \"Value\"").ToListAsync(cancellationToken)).Single();""")] = 1,
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorTrabajadoresContratistasEnBase.cs",
            """var filas = await dbContext.Database.SqlQuery<FilaTrabajador>($"SELECT * FROM public.app_inbound_tce_trabajadores_del_contrato({contratoAccesoId}, {reserva})").ToListAsync(cancellationToken);""")] = 1,

        // Mismo patrón para las cuentas de Identity (P1-M1): con RLS en
        // AspNetUsers, el login, la 2FA, la recuperación de contraseña y la
        // revalidación de la cookie buscan una cuenta antes de que exista
        // contexto de Tenant. Estas funciones SECURITY DEFINER (migración
        // 20260925184521_RlsAspNetUsers) exigen el contexto firmado (migración
        // OraculosTransversalesExigenContextoFirmado) y de ellas solo se lee el
        // TenantId; la fila se lee después por EF dentro del AmbitoTenantExplicito
        // de su Tenant. La unicidad global de nombre y correo
        // (ValidadorUnicidadGlobalCuenta) no recibe identificadores: solo un
        // booleano. Parámetros por EF.
        [("src/CaeManager.Infrastructure/Identity/AlmacenUsuarios.cs",
            """db.Database.SqlQuery<Guid?>($"SELECT app_tenant_de_cuenta({cuentaId}) AS \"Value\"")""")] = 1,
        [("src/CaeManager.Infrastructure/Identity/AlmacenUsuarios.cs",
            "await db.Database.SqlQuery<Guid>(")] = 2,
        [("src/CaeManager.Infrastructure/Identity/AlmacenUsuarios.cs",
            """db.Database.SqlQuery<bool>($"SELECT app_nombre_en_uso_por_otra_cuenta({nombreNormalizado}, {cuentaId}) AS \"Value\"")""")] = 1,
        [("src/CaeManager.Infrastructure/Identity/AlmacenUsuarios.cs",
            """db.Database.SqlQuery<bool>($"SELECT app_correo_en_uso_por_otra_cuenta({emailNormalizado}, {cuentaId}) AS \"Value\"")""")] = 1,
        // M-35: la cuenta emisora de una clave de API es de otro Tenant; la función devuelve
        // solo sus dos fechas (migración CuentaEmisoraCortaClaveApi). Parámetro por EF.
        [("src/CaeManager.Infrastructure/Identity/AlmacenUsuarios.cs",
            "(await db.Database.SqlQuery<EstadoCuentaEmisora>(")] = 1,

        // Alta autónoma (A3): SolicitudesAlta está cerrada (RLS con FORCE, sin políticas, sin privilegios para los roles
        // de la aplicación). El registro anónimo solo llega por dos funciones SECURITY DEFINER acotadas (migración
        // AccesoSolicitudesAltaPorFunciones): una inserta en Iniciada y la otra verifica el correo con el hash del token.
        // La existencia de una cuenta con el correo reutiliza la función de unicidad de AlmacenUsuarios, sin cuenta
        // propia (Guid.Empty). Solo devuelven sí/no o el resultado; todos los parámetros van por EF.
        [("src/CaeManager.Infrastructure/AltaAutonoma/AccesoSolicitudesAlta.cs",
            "await contexto.Database.ExecuteSqlAsync($\"\"\"")] = 1,
        // A4 (migración AltaDatosOrganizacionYCredencialContinuacion): la verificación pasa a dos funciones (mirar el
        // enlace sin gastarlo, para comparar la contraseña en la aplicación, y verificar), y el paso «Empresa» a una
        // tercera que responde solo el resultado y el Id de la propia Solicitud de alta, nada del Tenant propietario. La
        // cuarta (app_alta_consultar_continuacion) solo lee el estado de la continuación para recargar sin transicionar.
        [("src/CaeManager.Infrastructure/AltaAutonoma/AccesoSolicitudesAlta.cs",
            ".SqlQuery<FilaEnlace>($\"\"\"")] = 1,
        [("src/CaeManager.Infrastructure/AltaAutonoma/AccesoSolicitudesAlta.cs",
            ".SqlQuery<string>($\"\"\"")] = 2,
        [("src/CaeManager.Infrastructure/AltaAutonoma/AccesoSolicitudesAlta.cs",
            ".SqlQuery<FilaDatosOrganizacion>($\"\"\"")] = 1,
        [("src/CaeManager.Infrastructure/AltaAutonoma/AccesoSolicitudesAlta.cs",
            """.SqlQuery<bool>($"SELECT app_correo_en_uso_por_otra_cuenta({correoNormalizado}, {Guid.Empty}) AS \"Value\"")""")] = 1,

        // Alta autónoma (A8, DA-7): caducidad y borrado de datos personales de SolicitudesAlta, que sigue cerrada. Dos
        // funciones SECURITY DEFINER (migración CaducidadYBorradoSolicitudesAlta) con los plazos y el estado de origen
        // escritos dentro; el único parámetro, el tamaño del lote, va por EF. Solo devuelven un recuento.
        [("src/CaeManager.Infrastructure/AltaAutonoma/LimpiezaSolicitudesAlta.cs",
            """.SqlQuery<int>($"SELECT public.app_alta_caducar_solicitudes({tamanoLote}) AS \"Value\"")""")] = 1,
        [("src/CaeManager.Infrastructure/AltaAutonoma/LimpiezaSolicitudesAlta.cs",
            """.SqlQuery<int>($"SELECT public.app_alta_borrar_datos_personales({tamanoLote}) AS \"Value\"")""")] = 1,

        // Opción B del 2026-11-15 (hallazgo 1 de Codex, ronda 1): la baja y la corrección de la línea Inbound toman su fin
        // de vigencia del now() de la transacción, el mismo reloj que las políticas y el gate DN-7. Sin parámetros y sin
        // leer ninguna tabla.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/ProductoContratadoRepository.cs",
            """await dbContext.Database.SqlQuery<DateTime>($"SELECT now() AS \"Value\"").SingleAsync(cancellationToken),""")] = 1,

        // Hallazgos I02-I05 (auditoría de infraestructura, 2026-12-12): si se pierde la respuesta del COMMIT, la
        // transacción del Command recupera su resultado consultando el estado de su propia transacción en vez de repetir
        // la escritura. Solo funciones de pg_catalog sobre el identificador de la transacción propia, sin leer tablas; el
        // xid va parametrizado por EF.
        [("src/CaeManager.Infrastructure/Persistence/TransaccionDeComando.cs",
            """.SqlQuery<string>($"SELECT pg_catalog.pg_xact_status({anterior.Xid}::xid8) AS \"Value\"")""")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/TransaccionDeComando.cs",
            """? await dbContext.Database.SqlQuery<string>($"SELECT pg_catalog.pg_current_xact_id()::text AS \"Value\"").SingleAsync(ct)""")] = 1,

        // ADR-011 § 8.7, punto 3: Soporte TALVEG restablece la 2FA del Administrador único
        // desde una Sesión Privilegiada. Esa conexión lleva cae_app_soporte (solo
        // SELECT), así que Identity no puede escribir: la única puerta es la
        // función SECURITY DEFINER app_restablecer_segundo_factor_por_soporte
        // (migración RestablecimientoSegundoFactorPorSoporte), ejecutable solo
        // por ese rol, que vuelve a comprobar sesión, concesión y cuenta contra el
        // contexto RLS firmado antes de escribir. No lee filas: devuelve un código.
        // Los dos Guid van parametrizados por EF.
        [("src/CaeManager.Infrastructure/Plataforma/AjusteSegundoFactorPorPlataforma.cs", ".SqlQuery<string>(")] = 1,          // Decisiones del 2026-11-08: el código de app_cambiar_segundo_factor_tenant_por_plataforma, con la conexión de cae_app_soporte (solo SELECT). La función SECURITY DEFINER repite sesión, capacidad, Tenant objetivo, actor y motivo; los tres valores van parametrizados por EF.
        [("src/CaeManager.Infrastructure/Plataforma/ConcesionAdministradorPorPlataforma.cs", ".SqlQuery<string>(")] = 1,          // Decisión del 2026-10-30: el código de app_conceder_administrador_por_plataforma.
        [("src/CaeManager.Infrastructure/Plataforma/RevocacionOperadorCaeExternoPorSoporte.cs", ".SqlQuery<string>(")] = 1,          // Enmienda de ADR-004 § 12.2 (2026-10-26): Soporte TALVEG revoca la Delegación del Operador CAE externo con la conexión de cae_app_soporte (solo SELECT); la escritura es la función SECURITY DEFINER app_revocar_operador_cae_externo_por_soporte, que repite sesión, capacidad, Tenant objetivo y motivo, y devuelve un código. Mismo patrón que el segundo factor.
        [("src/CaeManager.Infrastructure/Identity/SegundoFactorDeCuentasIdentity.cs",
            ".SqlQuery<string>(")] = 1,

        // Contacto de seguridad del Tenant beneficiario (aviso de violaciones de seguridad, incremento 3a).
        // El Actor de Plataforma TALVEG lee la cola de propuestas y el vigente de cualquier Tenant: el filtro
        // de Tenant de EF se quita porque el actor no está en ese Tenant, y lo que acota las filas es la
        // política actor_de_plataforma_lee (AdminPlataforma global vigente sobre app_ctx_usuario_id()), además
        // del PuedeGlobalmenteAsync del handler. Validar y rechazar van por la función SECURITY DEFINER
        // app_resolver_contacto_seguridad, que repite concesión, cuenta de plataforma, estado y motivo, y
        // devuelve un código; los destinatarios del aviso, por app_destinatarios_aviso_seguridad, que lanza
        // 42501 sin la concesión. Valores parametrizados por EF. La segunda lectura sin await es la cuenta que
        // propuso un contacto, para la comprobación temprana de cuatro ojos, con la misma política de lectura.
        [("src/CaeManager.Infrastructure/Plataforma/ContactosSeguridadPlataforma.cs", "await contexto.ContactosSeguridadTenant.IgnoreQueryFilters().AsNoTracking()")] = 1,
        [("src/CaeManager.Infrastructure/Plataforma/ContactosSeguridadPlataforma.cs", "contexto.ContactosSeguridadTenant.IgnoreQueryFilters().AsNoTracking()")] = 2,
        [("src/CaeManager.Infrastructure/Plataforma/ContactosSeguridadPlataforma.cs", ".SqlQuery<string>(")] = 1,
        [("src/CaeManager.Infrastructure/Plataforma/ContactosSeguridadPlataforma.cs", ".SqlQuery<FilaDestinatarioAvisoSeguridad>(")] = 1,

        // Aviso de violaciones de seguridad, incremento 3b: la página del incidente lee los nombres de los
        // Tenants afectados, que son de otros Tenants (mismo criterio que la cola de contactos de seguridad).
        // Decidir, reclamar y resolver un envío van por app_decidir_incidente_seguridad,
        // app_reclamar_envio_aviso_seguridad y app_resolver_envio_aviso_seguridad, SECURITY DEFINER que repiten
        // contexto firmado, concesión AdminPlataforma global y cuenta de plataforma, y devuelven un código.
        // Valores parametrizados por EF.
        [("src/CaeManager.Infrastructure/Plataforma/IncidentesSeguridadPlataforma.cs", "return await contexto.Tenants.IgnoreQueryFilters().AsNoTracking()")] = 1,
        [("src/CaeManager.Infrastructure/Plataforma/IncidentesSeguridadPlataforma.cs", ".SqlQuery<string>(")] = 2,
        [("src/CaeManager.Infrastructure/Plataforma/IncidentesSeguridadPlataforma.cs", ".SqlQuery<FilaEnvioReclamado>(")] = 1,

        // DEC-36 y REC-208 (revisión extensa 2026-10-23, Z2-2): el acceso de Soporte TALVEG
        // a un documento sensible desde una Sesión Privilegiada queda registrado. Esa
        // conexión lleva cae_app_soporte (solo SELECT sobre RegistrosAccesoDocumentoSensible),
        // así que la única puerta es la función SECURITY DEFINER
        // app_registrar_acceso_documento_sensible_por_soporte (migración
        // RegistraAccesoDocumentoSensiblePorSoporte), ejecutable solo por ese rol, que vuelve
        // a comprobar la sesión y la concesión contra el contexto RLS firmado y pone ella
        // Tenant, actor y vía. No lee filas: devuelve un código. Los cinco valores van
        // parametrizados por EF.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/RegistroAccesoDocumentoSensibleRepository.cs",
            ".SqlQuery<string>(")] = 1,

        // Issue #2001: las lecturas bajo Sesión Privilegiada dejan fila en RegistrosActividadSoporte.
        // Misma razón que la entrada anterior: la conexión lleva cae_app_soporte (solo SELECT sobre la
        // tabla) y la única puerta es la función SECURITY DEFINER app_registrar_actividad_soporte_por_sesion
        // (migración RegistraActividadSoportePorSesionPrivilegiada), que comprueba la sesión contra el
        // contexto RLS firmado y pone actor real, Tenant objetivo y sesión. No lee filas: devuelve un
        // código. Los cuatro valores van parametrizados por EF.
        [("src/CaeManager.Infrastructure/Plataforma/RegistroLecturaSesionPrivilegiada.cs",
            ".SqlQuery<string>(")] = 1,

        // Incidentes de seguridad sospechados (plano de Plataforma): ningún rol de la
        // aplicación tiene INSERT ni UPDATE sobre IncidentesSeguridadSospechados, y quien
        // dispara la señal no puede leerlos para deduplicar. La única puerta es la función
        // SECURITY DEFINER app_registrar_incidente_seguridad (migración
        // AnadeIncidentesSeguridadSospechados), que deduplica bajo cerrojo y devuelve solo el
        // identificador. Los siete valores van parametrizados por EF.
        [("src/CaeManager.Infrastructure/Seguridad/Incidentes/RegistroIncidentesSeguridadEnBase.cs",
            ".SqlQuery<FilaIncidenteRegistrado>(")] = 1,

        // Anonimizar a un Trabajador enmascara sus datos personales en el historial de
        // auditoría (decisión de Chris, 2026-10-15). RegistrosAuditoria es de solo
        // inserción para cae_app_runtime; la única reescritura es la función SECURITY
        // DEFINER app_enmascarar_auditoria_de_trabajador_anonimizado (migración
        // EnmascaraAuditoriaDeTrabajadorAnonimizado), que toma el Tenant de app.tenant_id,
        // exige que el Trabajador esté anonimizado y solo pone "***" en sus campos
        // personales. Devuelve un recuento; el Guid va parametrizado por EF.
        [("src/CaeManager.Infrastructure/Auditing/EnmascaradoAuditoriaTrabajadorAnonimizado.cs",
            """.SqlQuery<int>($"SELECT app_enmascarar_auditoria_de_trabajador_anonimizado({trabajadorId}) AS \"Value\"")""")] = 1,

        // Detección de ciclos en la cadena de Relaciones Empresariales (auditoría
        // Módulo 5): un único WITH RECURSIVE en vez de una consulta por nivel.
        // Rodea el filtro global de EF, pero la tabla tiene FORCE ROW LEVEL
        // SECURITY (migración AgregarRelacionEmpresarial), así que la política
        // sigue acotando al Tenant propietario; los dos valores van como
        // parámetros posicionales {0}/{1}, no concatenados. Congelado al
        // ampliar el patrón a SqlQueryRaw< (2026-09-26), no es un uso nuevo.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/RelacionEmpresarialRepository.cs",
            "var cadena = await dbContext.Database.SqlQueryRaw<Guid>(")] = 1,

        // Comprobación de arranque de la identidad de conexión del tráfico. No
        // consulta ninguna tabla de negocio —solo current_user, pg_roles y
        // pg_class, catálogos del sistema— así que no hay filas de ningún
        // tenant que el filtro global pudiera dejar escapar. Tiene que ser SQL
        // crudo porque lo que mide no está modelado en EF ni podría estarlo: la
        // identidad efectiva de la sesión de PostgreSQL.
        [("src/CaeManager.Infrastructure/Persistence/VerificacionIdentidadDeRuntime.cs", "await using var comando = conexion.CreateCommand();")] = 1,

        // PD-A3: SET ROLE sobre la conexión que TenantRlsConnectionInterceptor
        // ya preparó (contexto.Database.GetDbConnection(), no una conexión
        // nueva) — mismo motivo que el interceptor: SET ROLE no tiene forma
        // parametrizada ni sentido en EF, es el mecanismo de mover el rol de
        // escritura acotada de Postgres, no un atajo alrededor de EF.
        [("src/CaeManager.Infrastructure/Plataforma/ElevacionEscrituraPrivilegiada.cs", "await using var comando = conexion.CreateCommand();")] = 1,

        // TenantSelladoInterceptor.FijarAsync: mismo
        // set_config('app.tenant_id', ...) parametrizado que
        // TenantRlsConnectionInterceptor de abajo, pero ejecutado dentro del
        // ámbito transaccional de un lote (no al abrir la conexión) para mover
        // y devolver el TenantId PROPIETARIO de una fila de auditoría de
        // Identity cuando difiere del tenant de sesión — ver el comentario de
        // la clase.
        [("src/CaeManager.Infrastructure/MultiTenancy/TenantSelladoInterceptor.cs", "await using var comando = conexion.CreateCommand();")] = 1,

        // TenantSelladoInterceptor.AplicarTenantDelLoteAsync (quinta revisión
        // de Codex de la conexión por operación): lee current_setting de
        // app.tenant_id y app.contexto justo antes de moverlos, para devolver
        // a la conexión exactamente lo que tenía. Sin parámetros, sin tablas.
        [("src/CaeManager.Infrastructure/MultiTenancy/TenantSelladoInterceptor.cs", "await using (var lectura = conexion.CreateCommand())")] = 1,

        // Segunda línea de defensa RLS (TenantRlsConnectionInterceptor): fija
        // la variable de sesión de Postgres app.tenant_id en cada apertura de
        // conexión con un comando parametrizado (set_config(...)), no SQL
        // interpolado — es el mecanismo en sí, no un atajo alrededor de EF.
        //
        // Sube de 1 a 3 con el enforcement de solo lectura del plano 3
        // (ADR-011 § 4bis.7.4): los otros dos son el SET ROLE al rol
        // cae_app_soporte cuando la petición viene por una sesión privilegiada,
        // y su RESET ROLE al cerrar. Los tres son sentencias fijas del código
        // sobre la sesión de Postgres — no consultan ni modifican datos, y
        // ninguna concatena valores de entrada. Es lo contrario de lo que este
        // ratchet vigila: no rodean a EF, configuran la conexión por debajo para
        // que EF quede MÁS restringido, no menos.
        //
        // Sube de 3 a 4 con las políticas RLS de los catálogos globales de
        // asignación: la cuarta fija app.tenant_origen_id, la variable que dice
        // desde qué tenant se opera. Hace falta aparte de app.tenant_id porque
        // esa refleja el workspace ACTIVO, que dentro de un workspace delegado es
        // el del propietario — con ella sola, un operador no encontraría nunca
        // las asignaciones que opera. Mismo carácter que las otras tres:
        // sentencia fija, parametrizada, sin tocar datos.
        //
        // Subió de 4 a 5 con las políticas RLS del plano de privilegio: la
        // quinta fijaba app.usuario_id, la identidad autenticada. Es una
        // COORDENADA, no una capacidad — deliberadamente no se llama
        // app.usuario_plataforma_id, porque ese nombre incrustaría en la
        // sesión una afirmación de privilegio. Ser de plataforma se deriva de
        // que existan filas de concesión que te nombren, no de lo que la
        // conexión declare al abrirse.
        //
        // Baja de 5 a 3 (mejora 🟠 #1 de la auditoría del Módulo 1,
        // 2026-08-31): las tres coordenadas de sesión (app.tenant_id,
        // app.tenant_origen_id, app.usuario_id) se combinaron en un único
        // comando parametrizado con tres parámetros — un solo viaje a
        // Postgres en vez de tres, en el camino más crítico de seguridad.
        // Los 3 que quedan son: el comando combinado de las tres variables,
        // el SET ROLE al rol cae_app_soporte, y su RESET ROLE al cerrar —
        // este último no se pudo combinar con el anterior porque SET ROLE no
        // admite parámetro y tiene que ir después por el orden que documenta
        // PrepararSesionAsync. Verificado con la suite de RLS y aislamiento
        // completa contra PostgreSQL real (109/109 antes y después) y una
        // mutación revertida que confirmó sensibilidad.
        [("src/CaeManager.Infrastructure/Persistence/Interceptors/TenantRlsConnectionInterceptor.cs", "await using var comando = connection.CreateCommand();")] = 3,

        // P6 (contexto RLS firmado): renovación del token app.contexto antes
        // de un comando en autocommit o de un BEGIN cuando pasó la mitad del
        // TTL. Mismo set_config parametrizado que la apertura, sobre la
        // conexión que el interceptor ya preparó; no lee ni escribe filas.
        // Sube de 1 a 2 (quinta revisión de Codex de la conexión por
        // operación): AbortarTransaccionAsync, un SELECT de un literal que no
        // es un entero para dejar abortada en PostgreSQL la transacción cuyo
        // rol no se pudo realinear tras un ROLLBACK TO SAVEPOINT. Sin
        // parámetros ni tablas.
        [("src/CaeManager.Infrastructure/Persistence/Interceptors/TenantRlsConnectionInterceptor.cs", "await using var comando = conexion.CreateCommand();")] = 2,

        // RealinearRolTrasPuntoDeGuardadoAsync: RESET ROLE y el SET ROLE del
        // rol deseado en un solo comando, tras un ROLLBACK TO SAVEPOINT. Los
        // identificadores son los dos roles literales del interceptor; SET
        // ROLE no admite parámetros.
        [("src/CaeManager.Infrastructure/Persistence/Interceptors/TenantRlsConnectionInterceptor.cs", "await using var comando = npgsql.CreateCommand();")] = 1,

        // P6: registro de la clave del contexto RLS en
        // app_privado.claves_contexto con la conexión PROPIETARIA — la única
        // identidad que puede escribir ese esquema (cae_app_runtime no tiene
        // ningún permiso sobre él); en staging y producción solo lo hace el
        // migrador. INSERT y DELETE de caducadas, parametrizados, sobre una
        // tabla fuera del modelo EF a propósito: la clave no debe ser una
        // entidad alcanzable desde ningún DbContext.
        [("src/CaeManager.Infrastructure/Persistence/ContextoRls/ClaveContextoRls.cs", "await using var comando = conexionPropietaria.CreateCommand();")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/ContextoRls/ClaveContextoRls.cs", "await using var limpieza = conexionPropietaria.CreateCommand();")] = 1,
        // P6: lectura de la clave cifrada por la conexión de tráfico. Solo
        // llama a app_claves_contexto_protegidas() (SECURITY DEFINER), que no
        // devuelve filas de ningún Tenant ni los rellenos HMAC.
        [("src/CaeManager.Infrastructure/Persistence/ContextoRls/ClaveContextoRls.cs", "await using var comando = conexion.CreateCommand();")] = 1,

        // Elección de líder entre réplicas con pg_try_advisory_lock/
        // pg_advisory_unlock: no existe equivalente en EF Core, así que va
        // por una conexión Npgsql propia con comandos parametrizados (uno
        // para adquirir el lock, otro para liberarlo).
        [("src/CaeManager.Infrastructure/Coordinacion/EleccionLiderPostgresService.cs", "await using (var comandoLock = new NpgsqlCommand(")] = 1,
        [("src/CaeManager.Infrastructure/Coordinacion/EleccionLiderPostgresService.cs", "await using var comandoUnlock = new NpgsqlCommand(")] = 1,

        // P1-M2: llamada parametrizada a app_asegurar_particiones_eventos, la
        // única función del particionado que runtime puede ejecutar (SECURITY
        // DEFINER; ni nombres ni SQL del llamador). No existe equivalente EF.
        [("src/CaeManager.Infrastructure/Auditing/ParticionesEventosHostedService.cs", "await using var orden = new NpgsqlCommand(")] = 1,

        // Retención de 12 meses de RegistrosInicioSesion: llamada sin
        // parámetros a app_purgar_inicios_sesion (SECURITY DEFINER, corte fijo
        // dentro de la función, runtime solo tiene EXECUTE). No existe
        // equivalente EF para invocar una función que devuelve un escalar.
        // La propia función llama a app_purgar_cotejos_cif_inbound, que borra de
        // ConsultasCifInbound los cotejos de CIF con más de 12 meses en todos los Tenants.
        [("src/CaeManager.Infrastructure/Seguridad/PurgaIniciosSesionHostedService.cs", ".SqlQuery<int>($\"SELECT public.app_purgar_inicios_sesion() AS \\\"Value\\\"\")")] = 1,
        // Conservación de 12 meses de SesionesUsuario, en la misma pasada y con el
        // mismo criterio: app_purgar_sesiones_usuario, sin parámetros.
        [("src/CaeManager.Infrastructure/Seguridad/PurgaIniciosSesionHostedService.cs", ".SqlQuery<int>($\"SELECT public.app_purgar_sesiones_usuario() AS \\\"Value\\\"\")")] = 1,
        // Conservación de 5 años de los registros de auditoría: app_purgar_registros_auditoria
        // (SECURITY DEFINER, corte fijo dentro). El único parámetro, un booleano interpolado
        // que EF envía como parámetro, elige entre contar y borrar.
        [("src/CaeManager.Infrastructure/Retencion/PurgaRegistrosCaducados.cs", ".SqlQuery<int>($\"SELECT public.app_purgar_registros_auditoria({simular}) AS \\\"Value\\\"\")")] = 1,
        // Revocación de sesión en servidor: cada revalidación (cookie y circuito)
        // pregunta a app_sesion_vigente (SECURITY DEFINER, solo un booleano) antes
        // de que haya Tenant en el contexto. Parámetros interpolados de
        // FormattableString: EF los envía como parámetros, no como texto.
        [("src/CaeManager.Infrastructure/Identity/RegistroSesionesUsuario.cs", ".SqlQuery<bool>($\"SELECT public.app_sesion_vigente({sid}, {usuarioId}) AS \\\"Value\\\"\")")] = 1,
        // Revocar varias sesiones tras un cambio de credencial o en «cerrar en todos los
        // dispositivos»: app_revocar_sesiones_de_cuenta (SECURITY DEFINER, contexto firmado y
        // Tenant de la cuenta), porque quien llega por un enlace de correo no firma el contexto
        // como esa cuenta y el UPDATE bajo solo_la_propia_cuenta_revoca devolvería 0 sin error.
        [("src/CaeManager.Infrastructure/Identity/RegistroSesionesUsuario.cs", ".SqlQuery<int>($\"SELECT public.app_revocar_sesiones_de_cuenta({usuarioId}, {conservar}) AS \\\"Value\\\"\")")] = 1,
        // Revalidación del circuito en una Sesión Privilegiada: app_cuenta_firmada_vigente
        // (SECURITY DEFINER, solo un booleano) compara el sello sin que cae_app_soporte lea
        // la cuenta. La cuenta no es un argumento: sale del contexto RLS firmado.
        [("src/CaeManager.Infrastructure/Identity/VigenciaSesionCuenta.cs", ".SqlQuery<bool>($\"SELECT public.app_cuenta_firmada_vigente({sello}) AS \\\"Value\\\"\")")] = 1,
        // Login externo de un lote de cuentas bajo Sesión Privilegiada: cae_app_soporte no lee
        // AspNetUserLogins (sin RLS) y pregunta a app_cuenta_tiene_login_externo (SECURITY DEFINER,
        // solo un booleano, acotada al Tenant firmado). Antes, la identidad efectiva decide la vía.
        [("src/CaeManager.Infrastructure/Autorizacion/DirectorioUsuariosTenant.cs", "await identidad.Database.SqlQueryRaw<string>(\"SELECT current_user::text AS \\\"Value\\\"\")")] = 1,
        [("src/CaeManager.Infrastructure/Autorizacion/DirectorioUsuariosTenant.cs", "return (await identidad.Database.SqlQuery<Guid>(")] = 1,

        // P1-M3: transición de __EFMigrationsHistory a la línea base
        // compactada, con la conexión PROPIETARIA y solo desde el migrador.
        // Cerrojo consultivo, LOCK TABLE, lectura del historial y DELETE e
        // INSERT parametrizados sobre esa tabla, que no es de ningún Tenant ni
        // está en el modelo EF.
        [("src/CaeManager.Infrastructure/Persistence/Migraciones/TransicionLineaBaseCompactada.cs", "await using (var cerrojo = new NpgsqlCommand(")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/Migraciones/TransicionLineaBaseCompactada.cs", "await using (var existe = new NpgsqlCommand(")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/Migraciones/TransicionLineaBaseCompactada.cs", "await using (var bloqueo = new NpgsqlCommand(")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/Migraciones/TransicionLineaBaseCompactada.cs", "await using (var lectura = new NpgsqlCommand(")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/Migraciones/TransicionLineaBaseCompactada.cs", "await using (var borrado = new NpgsqlCommand(")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/Migraciones/TransicionLineaBaseCompactada.cs", "await using (var alta = new NpgsqlCommand(")] = 1,

        // Retirada de tenant de demo (incidente de siembra parcial del
        // 2026-08-28): borra POR COMPLETO un tenant, así que tiene que
        // alcanzar también las filas ya soft-deleted de ese tenant — el
        // mismo motivo que las Restaurar*Command de arriba, pero para el
        // tenant entero en vez de una fila. El TenantId se comprueba a mano
        // en el Where() que sigue a cada IgnoreQueryFilters(), y el tenant en
        // sí ya pasó por la allowlist de RetiradaTenantDemoService.NombresTenantsDeDemo
        // antes de llegar aquí — nunca se resuelve del ambiente.
        [("src/CaeManager.Infrastructure/MultiTenancy/RetiradaTenantDemoService.cs", "await dbContext.Set<TEntidad>().IgnoreQueryFilters().Where(e => e.TenantId == tenantId).ToListAsync(cancellationToken);")] = 1,
        [("src/CaeManager.Infrastructure/MultiTenancy/RetiradaTenantDemoService.cs", "var tenant = await dbContext.Tenants.IgnoreQueryFilters()")] = 1,
        // Los filtros guardados son por Tenant desde el 2026-10-08, pero pertenecen a un
        // usuario: al retirar el Tenant de demo se borran los de SUS usuarios, también los
        // que hubieran guardado operando sobre otro Tenant. El Where() acota por UsuarioId.
        [("src/CaeManager.Infrastructure/MultiTenancy/RetiradaTenantDemoService.cs", "await dbContext.FiltrosGuardados.IgnoreQueryFilters().Where(f => idsUsuarios.Contains(f.UsuarioId) && f.TenantId != tenantId).ExecuteDeleteAsync(cancellationToken);")] = 1,
        // Igual que los filtros guardados: el orden de cajas de las fichas 360 es por Tenant y de
        // un usuario. El Where() acota por UsuarioId.
        [("src/CaeManager.Infrastructure/MultiTenancy/RetiradaTenantDemoService.cs", "await dbContext.OrdenesCajasFicha.IgnoreQueryFilters().Where(o => idsUsuarios.Contains(o.UsuarioId) && o.TenantId != tenantId).ExecuteDeleteAsync(cancellationToken);")] = 1,
        // Las tarifas que un Operador CAE externo fijó al Tenant retirado son filas del Operador (TenantId ajeno): el
        // barrido genérico por TenantId no las alcanza. El Where() acota por PropietarioTenantId, el Tenant retirado.
        [("src/CaeManager.Infrastructure/MultiTenancy/RetiradaTenantDemoService.cs", "await dbContext.TarifasOperadorCae.IgnoreQueryFilters().Where(t => t.PropietarioTenantId == tenantId && t.TenantId != tenantId).ExecuteDeleteAsync(cancellationToken);")] = 1,
        [("src/CaeManager.Infrastructure/MultiTenancy/RetiradaTenantDemoService.cs", "await dbContext.CobrosLiquidacionOperadorCae.IgnoreQueryFilters().Where(c => c.PropietarioTenantId == tenantId && c.TenantId != tenantId).ExecuteDeleteAsync(cancellationToken);")] = 1,
        // Retirada del piloto Outbound: antes de borrar las filas de un Tenant borra del almacén los PDF
        // de sus documentos, y tiene que alcanzar también los DESCARTADOS (borrado lógico), cuyo fichero
        // sigue en disco. Lectura con la identidad no privilegiada, dentro del ámbito del Tenant (RLS), y
        // con el TenantId del Tenant ya validado en el Where() de la línea siguiente.
        [("src/CaeManager.Infrastructure/Persistence/Seed/PilotoOutboundRetirada.cs", "var deDocumentos = await dbContextNoPrivilegiado.Documentos.IgnoreQueryFilters()")] = 1,

        // Siembra administrativa de la demo a dirección (modo de CLI, nunca el
        // arranque normal): las tres lecturas buscan Tenants por su nombre EXACTO
        // del lote de demo (NombresTenantsDelLote), que es justo lo que el filtro
        // global de borrado lógico excluiría si alguno estuviera eliminado. Dos
        // sirven de guarda (falla cerrado si un Tenant del lote ya existe sin
        // marcador de demo; la retirada valida el lote entero con identidad no
        // privilegiada antes de elevar) y la tercera fija el marcador sobre el
        // Tenant que la propia siembra acaba de crear, por Id.
        [("src/CaeManager.Infrastructure/Persistence/Seed/SiembraDemoDireccionAdministrativa.cs", "var existentes = await dbContext.Tenants.IgnoreQueryFilters()")] = 1,
        // Bootstrap administrativo: incluye soft delete para no reponer eliminaciones humanas.
        // La consulta conserva el filtro explícito m.TenantId == tenantId.
        [("src/CaeManager.Infrastructure/Persistence/Seed/PlantillasRespuestaSeeder.cs", "var existentes = await contextoBootstrap.MacrosRespuesta.IgnoreQueryFilters()")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/Seed/SiembraDemoDireccionAdministrativa.cs", "var id = await dbContextNoPrivilegiado.Tenants.IgnoreQueryFilters()")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/Seed/SiembraDemoDireccionAdministrativa.cs", "var tenant = await dbContext.Tenants.IgnoreQueryFilters().SingleAsync(t => t.Id == tenantId, cancellationToken);")] = 1,

        // Reclamo atómico de la cola de análisis IA y de la cola de webhooks
        // (auditoría de colas, 2026-08-30, hallazgo crítico #1): FOR UPDATE
        // SKIP LOCKED no tiene equivalente en LINQ/EF Core, así que el SELECT
        // que reclama el siguiente trabajo/evento pendiente va por SQL
        // interpolado (parametrizado por EF, no concatenado a mano) dentro de
        // una transacción corta que el propio método abre y confirma. Sin
        // esto, dos réplicas podían reclamar la misma fila si el advisory
        // lock de elección de líder se perdía a mitad de un lote.
        // La segunda bloquea por Id, también con FOR UPDATE, la fila de un reclamo cuya confirmación quedó sin respuesta, para
        // ver si sigue siendo el mismo. Las dos, compuestas por EF con el filtro global.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/TrabajoAnalisisDocumentoRepository.cs", ".FromSqlInterpolated($\"\"\"")] = 2,
        // Y la versión de esa misma fila (xmin), que no está en el modelo de EF: distingue el reclamo propio de otro posterior.
        // No lleva el filtro global, pero el Id va parametrizado y es el de la fila que la consulta anterior ya leyó con él y dejó
        // bloqueada en la misma transacción; la RLS del Tenant propietario sigue aplicando. Solo devuelve ese identificador.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/TrabajoAnalisisDocumentoRepository.cs", ".SqlQuery<string>($\"\"\"SELECT trabajos.xmin::text AS \"Value\" FROM \"TrabajosAnalisisDocumento\" trabajos WHERE trabajos.\"Id\" = {id}\"\"\")")] = 1,
        // Tres en la de webhooks. La última bloquea con FOR UPDATE la fila de un evento en proceso antes de decidir sobre
        // ella, y la comparten la renovación del reclamo al repetir una ingesta que chocó y la recuperación de un estancado.
        // La otra bloquea por Id la fila de un reclamo cuya confirmación quedó sin respuesta, para ver si sigue siendo el mismo.
        // Las tres, compuestas por EF con el filtro global.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/EventoWebhookRepository.cs", ".FromSqlInterpolated($\"\"\"")] = 3,
        // Y la versión de esa misma fila (xmin), que no está en el modelo de EF: distingue el reclamo que se leyó de otro posterior.
        // No lleva el filtro global, pero el Id va parametrizado y es el de la fila que la consulta anterior ya leyó con él y dejó
        // bloqueada en la misma transacción; la RLS del Tenant propietario sigue aplicando. Solo devuelve ese identificador.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/EventoWebhookRepository.cs", ".SqlQuery<string>($\"\"\"SELECT eventos.xmin::text AS \"Value\" FROM \"EventosWebhook\" eventos WHERE eventos.\"Id\" = {id}\"\"\")")] = 1,
        // Bandeja de salida (IN-41b): el reclamo del lote del despachador, por el mismo motivo (FOR UPDATE SKIP LOCKED),
        // con el TenantId explícito además de la RLS y dentro de la estrategia de ejecución; compuesto por EF con el
        // filtro global, sin IgnoreQueryFilters.
        [("src/CaeManager.Infrastructure/BandejaSalida/DespachadorBandejaSalida.cs", ".FromSqlInterpolated($\"\"\"")] = 1,

        // Una verificación IA que llega tarde no pisa una decisión manual:
        // la comprobación y la escritura van en una transacción que bloquea
        // con FOR UPDATE la fila del Documento y las de sus revisiones, y EF
        // no expresa FOR UPDATE. Repite a mano el Tenant propietario y el
        // soft delete del filtro global; valores parametrizados por EF.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/TransaccionDocumentoBloqueado.cs", "var versiones = await dbContext.Database.SqlQuery<Guid>($\"\"\"")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/Repositories/TransaccionDocumentoBloqueado.cs", "await dbContext.Database.SqlQuery<int>($\"\"\"")] = 1,

        // FS-25: candado de cartera por cuenta (pg_advisory_xact_lock y su
        // variante compartida) entre la desactivación con traspaso y cualquier
        // reasignación. No lee ni escribe filas, así que no salta ni el filtro
        // global ni la RLS; EF Core no tiene equivalente. ExecuteSqlAsync con
        // cadena interpolada va parametrizado, y el propio candado exige una
        // transacción abierta.
        [("src/CaeManager.Infrastructure/Persistence/BloqueoCarteraUsuario.cs", "return dbContext.Database.ExecuteSqlAsync(")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/BloqueoCarteraUsuario.cs", "await dbContext.Database.ExecuteSqlAsync(")] = 1,

        // Acceso vigente al guardar: SELECT … FOR SHARE, sin equivalente en EF Core, de las filas que dan acceso a la cuenta
        // (delegaciones, sus asignaciones, Asignaciones de Operación y de Cartera). Son catálogos sin filtro global: cada
        // sentencia va parametrizada y acotada al Tenant propietario activo, la RLS de la conexión la acota además, no devuelve
        // filas al código y exige una transacción abierta. Las cuatro tablas pasan por la misma línea: lo único que se compone
        // como texto es el nombre de la tabla, constante en la propia clase.
        [("src/CaeManager.Infrastructure/Persistence/BloqueoAccesoEfectivo.cs", "await dbContext.Database.ExecuteSqlAsync(retener, cancellationToken);")] = 1,
        // Y antes de cada una, si alguien espera ya para cambiar una de esas mismas filas (pg_locks, sin equivalente en EF Core):
        // la retirada en espera pasa antes que las escrituras nuevas. Mismo filtro, mismos parámetros y misma RLS; devuelve un booleano.
        [("src/CaeManager.Infrastructure/Persistence/BloqueoAccesoEfectivo.cs", "if ((await dbContext.Database.SqlQuery<bool>(hayRetiradaEnEspera).ToListAsync(cancellationToken)).Single())")] = 1,

        // D1 de cobros (2026-11-04): mismo candado de asesoramiento, por Tenant y por
        // Subscription de Stripe, entre el webhook, el alta manual y la resincronización.
        // Mismas razones que el de cartera: no toca filas y exige transacción.
        [("src/CaeManager.Infrastructure/Persistence/BloqueoSuscripcionStripe.cs", "return dbContext.Database.ExecuteSqlAsync(")] = 1,
        [("src/CaeManager.Infrastructure/Persistence/BloqueoSuscripcionStripe.cs", "await dbContext.Database.ExecuteSqlAsync(")] = 1,

        // Cambio de CIF de una Empresa (defecto B de Inbound): FOR UPDATE de la Empresa
        // y FOR SHARE de sus contratos de acceso antes de releer si hay uno vinculado.
        // EF Core no expresa FOR UPDATE/FOR SHARE; va parametrizado, corre bajo la RLS de
        // cae_app_runtime sin cambio de identidad ni IgnoreQueryFilters, y solo bloquea
        // filas del Tenant activo. Dos más para el carné (decisiones A-3 y A-4 de Inbound,
        // 2026-12-12): FOR SHARE de los contratos del Trabajador y de sus Centros antes de
        // emitir o regenerar, con las mismas garantías. La quinta es del cambio de CIF: FOR NO KEY
        // UPDATE de los Trabajadores de la Empresa, frente a una asignación suya a la vez.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/UsoCifEmpresaContratistaEnBase.cs", "await dbContext.Database.ExecuteSqlAsync(")] = 5,
        // Atajo «vincular como en el contrato» (DECISION_LOG 2026-12-06): FOR SHARE de la
        // Empresa contratista antes de releer la referencia, frente al FOR UPDATE del cambio
        // de CIF de arriba. Mismas razones: parametrizado, bajo la RLS de cae_app_runtime y
        // solo sobre una fila del Tenant activo.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/BloqueoEmpresaContratistaDelAtajoEnBase.cs", "await dbContext.Database.ExecuteSqlAsync(")] = 1,
        // Asignar Trabajadores del Tenant TEC (revisión Codex de la PR #483, hallazgo 2): FOR SHARE de las filas de los
        // Trabajadores pedidos dentro de la transacción del guardado, frente a su baja o anonimización. Mismas razones:
        // parametrizado (el array de Ids), bajo la RLS de cae_app_runtime y solo sobre filas del Tenant activo.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/BloqueoTrabajadoresAsignablesEnBase.cs", "await dbContext.Database.ExecuteSqlAsync(")] = 1,
        // Subida del Tenant TEC a un requerimiento (revisión Codex de la PR #568, hallazgo 1): FOR SHARE de la asignación sin
        // retirar de la pareja contrato y Trabajador antes de comprobarla, frente a la retirada y al rechazo del Tenant TCE; y un
        // SELECT 1 tras la operación, que falla (25P02) si una sentencia tragada dejó la transacción abortada y el COMMIT sería un
        // ROLLBACK silencioso. Parametrizado, bajo la RLS de cae_app_runtime y solo sobre filas del Tenant activo.
        // La segunda es el candado del original (sujeto y tipo propio): solo pg_advisory_xact_lock, con la clave parametrizada.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/BloqueoAsignacionTrabajadorContratoEnBase.cs", "await dbContext.Database.ExecuteSqlAsync(")] = 2,
        [("src/CaeManager.Infrastructure/Inbound/Persistence/BloqueoAsignacionTrabajadorContratoEnBase.cs", "await dbContext.Database.ExecuteSqlAsync($\"SELECT 1\", cancellationToken);")] = 1,
        // FOR SHARE del contrato de acceso antes de leerlo en los escritores que lo exigen abierto
        // («No aplica», ajustes de requisito y Actividades), frente al UPDATE del cierre. Mismas
        // razones: parametrizado, bajo la RLS de cae_app_runtime y solo sobre una fila del Tenant activo.
        // Devuelve el Id bloqueado para que, sin fila, el repositorio responda «no encontrado» en vez de
        // devolver un contrato leído sin bloqueo.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/ContratoAccesoRepository.cs", "var bloqueadas = await dbContext.Database.SqlQuery<Guid>($\"\"\"")] = 1,
        // Intento sin espera del webhook (pg_try_advisory_xact_lock): devuelve un booleano, sin filas.
        [("src/CaeManager.Infrastructure/Persistence/BloqueoSuscripcionStripe.cs", "return (await dbContext.Database.SqlQuery<bool>(")] = 1,

        // Decisión D-3: mismo candado, para que suspender y reactivar un Tenant no se pisen.
        [("src/CaeManager.Infrastructure/Persistence/BloqueoEstadoOperativoTenant.cs", "return dbContext.Database.ExecuteSqlAsync(")] = 1,

        // Topes de lecturas con IA: mismo candado, por Tenant, para que dos lecturas a la vez no ocupen el último hueco.
        // Parametrizado y sin leer ni escribir filas: las cuenta EF, con el filtro de Tenant y la RLS puestos.
        [("src/CaeManager.Infrastructure/DocumentosIa/ReservaLecturasIa.cs", "await contexto.Database.ExecuteSqlAsync(")] = 1,

        // #2010, D-7 (revisión Codex P2 de la PR #2274): la activación de un subencargado cierra las altas de Tenant
        // propietario con LOCK TABLE en modo SHARE y lock_timeout local. Texto constante, sin parámetros; no lee ni escribe filas.
        [("src/CaeManager.Infrastructure/Persistence/CerrojoAltasTenantPropietario.cs", "return dbContext.Database.ExecuteSqlRawAsync(\"SET LOCAL lock_timeout = '5s'; LOCK TABLE public.\\\"Tenants\\\" IN SHARE MODE\", cancellationToken);")] = 1,

        // Regla A-1 (revisión Codex de la PR #2074): mismo candado, por Tenant, para que el alta de un
        // Documento de Empresa y la de un acceso de plataforma no se pierdan el par. No toca filas. Va con el siguiente.

        // D-P11 (revisión Codex r1 de la PR #2193, ALTO): mismo candado, por Tenant propietario, para que dos altas o
        // restauraciones concurrentes no dejen dos Empresas propias activas. Solo toma pg_advisory_xact_lock; no toca filas.
        // Los dos lo toman en CandadoDeTenantConTope, con el mismo tope de espera (lock_timeout local, repuesto después).
        [("src/CaeManager.Infrastructure/Persistence/CandadoDeTenantConTope.cs", "await dbContext.Database.ExecuteSqlAsync(")] = 1,

        // lectura con FOR SHARE, parametrizada y con filtro de Tenant explicito, que coteja el CIF con la unica Empresa propia viva.
        [("src/CaeManager.Infrastructure/Persistence/Repositories/CifPropietarioTenantRepository.cs", "var cifs = await dbContext.Database.SqlQuery<string?>($\"\"\"")] = 1,

        // #2008 (D-8), una exportación completa cada 24 h por Tenant: mismo patrón de candado por Tenant propietario
        // para que dos solicitudes concurrentes no pasen las dos la comprobación del límite. Solo toma
        // pg_advisory_xact_lock con la clave interpolada como parámetro; no toca filas.
        [("src/CaeManager.Infrastructure/Exportacion/CandadoExportacionCompleta.cs", "await dbContext.Database.ExecuteSqlAsync(")] = 1,

        // AF-01, hallazgo 6 de la auditoría Inbound: candado por Tenant propietario y cuenta para que guardar una selección
        // antigua de Centros de Control de acceso no retire lo que otra persona acaba de asignar. Solo toma
        // pg_advisory_xact_lock con la clave interpolada como parámetro; no toca filas.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/UsuarioControlAccesoCentroRepository.cs", "return dbContext.Database.ExecuteSqlAsync(")] = 1,

        // Hallazgo 5 de la auditoría de portería: el registro de entrada y salida se serializa por Tenant TCE, Centro, Tenant
        // TEC y Trabajador con el mismo patrón de candado (pg_advisory_xact_lock, clave interpolada como parámetro, espacio
        // propio). No lee ni escribe filas, así que no salta el filtro global ni la RLS; exige una transacción abierta.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/RegistroAccesoRepository.cs", "return dbContext.Database.ExecuteSqlAsync(")] = 1,

        // Portería: FOR SHARE impide cambiar la serie o revocar la credencial entre la comprobación y el registro.
        // Bajo RLS, con el Tenant propietario y el identificador parametrizados, en la transacción del registro.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/RegistroAccesoRepository.cs", "var filas = await dbContext.Database.SqlQuery<Guid>($\"\"\"")] = 1,
        // app_inbound_tce_coteja_salida solo devuelve la coincidencia para la última entrada abierta
        // del Tenant TCE firmado y el mismo Trabajador. FOR SHARE protege la ficha del Tenant TEC al guardar.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/RegistroAccesoRepository.cs", "return dbContext.Database.SqlQuery<bool>($\"\"\"")] = 1,

        // #2008: el servicio de fondo reclama la solicitud pendiente del Tenant en curso con FOR UPDATE SKIP LOCKED,
        // como TrabajoAnalisisDocumentoRepository, para que dos réplicas no generen la misma exportación si la
        // elección de líder se pierde a mitad. Corre bajo cae_app_runtime con el Tenant explícito: RLS acota la fila.
        // La segunda bloquea por Id, con FOR UPDATE, una fila antes de decidir sobre ella: la de un reclamo cuya confirmación
        // quedó sin respuesta, para ver si sigue siendo el mismo, y la que un barrido va a dar por estancada, para volver a
        // comprobar que lo está. Las dos, compuestas por EF con el filtro global.
        [("src/CaeManager.Infrastructure/Exportacion/GeneradorExportacionCompletaHostedService.cs", ".FromSqlInterpolated($\"\"\"")] = 2,
        // Y la versión de esa fila (xmin), que no está en el modelo de EF. No lleva el filtro global, pero el Id va
        // parametrizado y es el de la fila que la consulta anterior ya leyó con él y dejó bloqueada en la misma
        // transacción; la RLS del Tenant propietario sigue aplicando. Solo devuelve ese identificador.
        [("src/CaeManager.Infrastructure/Exportacion/GeneradorExportacionCompletaHostedService.cs", ".SqlQuery<string>($\"\"\"SELECT s.xmin::text AS \"Value\" FROM \"SolicitudesExportacionCompleta\" s WHERE s.\"Id\" = {id}\"\"\")")] = 1,

        // Decisión del 2026-10-30, un Tenant no se queda sin Administrador: el candado de
        // los Administradores del Tenant (misma clave que app_bloquear_administradores_de_tenant,
        // que el runtime no puede ejecutar). Mismo régimen que el de cartera: no lee ni
        // escribe filas, va parametrizado y exige transacción abierta.
        [("src/CaeManager.Infrastructure/Persistence/AdministradoresDelTenant.cs", "return dbContext.Database.ExecuteSqlAsync(")] = 1,

        // ASVS V2.8.4: el último paso TOTP aceptado de la cuenta se guarda con una comparación e
        // intercambio atómica (INSERT … ON CONFLICT DO UPDATE … WHERE valor = el leído), para que dos
        // envíos simultáneos del mismo código o dos réplicas no lo acepten los dos. EF Core no tiene
        // equivalente sin pasar por UserManager, que guardaría la cuenta entera y dejaría una fila
        // permanente en RegistrosAuditoria por cada inicio de sesión. AspNetUserTokens no tiene RLS ni
        // filtro global; la sentencia va parametrizada y solo toca la fila de esa cuenta.
        [("src/CaeManager.Infrastructure/Identity/RegistroUltimoPasoTotp.cs", "await Contexto.Database.ExecuteSqlAsync($\"\"\"")] = 1,

        // Estado materializado (PR 3 y 3b): el escritor compara con lo guardado por lotes con unnest (borra lo que sobra,
        // actualiza solo las columnas calculadas de lo que cambió e inserta lo nuevo), una sentencia por tabla más la de la
        // versión. EF no puede: un Update() completo choca con el permiso de UPDATE por columnas (42501) y el rastreador
        // pasaría filas derivadas por la auditoría. No salta ni la RLS (FORCE, WITH CHECK) ni el filtro: el TenantId sale de
        // app.tenant_id de la conexión y cada DELETE o UPDATE solo alcanza filas del Tenant; valores en NpgsqlParameter.
        // PR 4b: las tres sentencias de filas cuentan lo que cambiaron (RETURNING + SqlQueryRaw<int>, sin componer) para
        // subir la versión solo si cambió alguna fila. Tope de espera y cerrojo exclusivo del Tenant van por
        // CerrojosEstadoMaterializado. PR 12: la subida de la versión (WHERE/VALUES con el TenantId de app.tenant_id, sin
        // parámetros de usuario) devuelve TenantId y versión (CTE con RETURNING + SqlQueryRaw<VersionSubida>, sin componer)
        // para anotar el aviso de frescura con la versión exacta.
        [("src/CaeManager.Infrastructure/EstadoMaterializado/EscritorEstadoMaterializado.cs", "var subidas = await dbContext.Database.SqlQueryRaw<VersionSubida>(sql).ToListAsync(ct);")] = 1,
        [("src/CaeManager.Infrastructure/EstadoMaterializado/EscritorEstadoMaterializado.cs", "(await dbContext.Database.SqlQueryRaw<int>(sql, parametros).ToListAsync(ct)).Single();")] = 1,
        // Recálculo en línea del estado materializado (PR 4a, diseño § 4.3-4.5). IgnoreQueryFilters: las raíces de un
        // documento, canal o evento borrado lógicamente (el borrado es la acción) salen de la fila borrada; cada consulta
        // lleva el predicado de TenantId explícito (el de app.tenant_id de la conexión) además de la RLS forzada, así que
        // solo salta el filtro de borrado lógico, nunca el de Tenant. SQL crudo (interpolado, parámetros de Npgsql):
        // cerrojos consultivos pg_advisory_xact_lock(_shared) del Tenant y de la clausura, lectura de app.tenant_id, si
        // existe la fila de VersionesEstadoTenant del Tenant y el encolado en RecalculosPendientes con el TenantId de la
        // conexión; la RLS (FORCE, WITH CHECK) rige en todas.
        [("src/CaeManager.Infrastructure/EstadoMaterializado/RecalculoEstadoEnLinea.cs", "var titulares = await dbContext.Set<Documento>().IgnoreQueryFilters()")] = 1,
        [("src/CaeManager.Infrastructure/EstadoMaterializado/RecalculoEstadoEnLinea.cs", "afectados.UnionWith(await dbContext.Set<CanalGestionDocumental>().IgnoreQueryFilters()")] = 1,
        [("src/CaeManager.Infrastructure/EstadoMaterializado/RecalculoEstadoEnLinea.cs", "var centroDeProyecto = await dbContext.Set<Proyecto>().IgnoreQueryFilters()")] = 1,
        [("src/CaeManager.Infrastructure/EstadoMaterializado/RecalculoEstadoEnLinea.cs", "trabajadores.UnionWith(await dbContext.Set<ProyectoTecnico>().IgnoreQueryFilters()")] = 1,
        // PR 4b: los cerrojos, la lectura de app.tenant_id, la existencia de la versión y el tope de espera salen de
        // RecalculoEstadoEnLinea a CerrojosEstadoMaterializado (los comparten el recálculo en línea, el escritor y la cola),
        // con el mismo SQL interpolado.
        [("src/CaeManager.Infrastructure/EstadoMaterializado/CerrojosEstadoMaterializado.cs", "? dbContext.Database.ExecuteSqlAsync($\"\"\"")] = 1,
        [("src/CaeManager.Infrastructure/EstadoMaterializado/CerrojosEstadoMaterializado.cs", ": dbContext.Database.ExecuteSqlAsync($\"\"\"")] = 1,
        [("src/CaeManager.Infrastructure/EstadoMaterializado/CerrojosEstadoMaterializado.cs", "(await dbContext.Database.SqlQuery<Guid?>($\"\"\"")] = 1,
        [("src/CaeManager.Infrastructure/EstadoMaterializado/CerrojosEstadoMaterializado.cs", "(await dbContext.Database.SqlQuery<bool>($\"\"\"")] = 1,
        // Intento sin espera del cerrojo compartido del Tenant (pg_try_advisory_xact_lock_shared).
        [("src/CaeManager.Infrastructure/EstadoMaterializado/CerrojosEstadoMaterializado.cs", "return (await dbContext.Database.SqlQuery<bool>($\"\"\"")] = 1,
        // Tope de espera de cerrojo del recálculo: lee y fija lock_timeout de la transacción (set_config local).
        [("src/CaeManager.Infrastructure/EstadoMaterializado/CerrojosEstadoMaterializado.cs", "var anterior = (await dbContext.Database.SqlQuery<string>($\"\"\"")] = 1,
        [("src/CaeManager.Infrastructure/EstadoMaterializado/CerrojosEstadoMaterializado.cs", "await dbContext.Database.ExecuteSqlAsync($\"\"\"")] = 1,
        // Cola RecalculosPendientes (PR 4b): encolado con deduplicación (NOT EXISTS … FOR KEY SHARE SKIP LOCKED, para que
        // una entrada ya reclamada no tape la nueva), reclamo con FOR UPDATE OF p SKIP LOCKED (SqlQuery sin componer: EF no
        // expresa el cerrojo de fila), borrado de lo procesado, anotación del fallo y resumen para la marca «recalculando».
        // Todo con el TenantId de app.tenant_id de la conexión, en predicado explícito y bajo la RLS forzada (WITH CHECK).
        [("src/CaeManager.Infrastructure/EstadoMaterializado/ColaEstadoMaterializado.cs", "dbContext.Database.ExecuteSqlAsync($\"\"\"")] = 1,
        [("src/CaeManager.Infrastructure/EstadoMaterializado/ColaEstadoMaterializado.cs", "dbContext.Database.SqlQuery<EntradaColaEstado>($\"\"\"")] = 1,
        [("src/CaeManager.Infrastructure/EstadoMaterializado/ColaEstadoMaterializado.cs", "return dbContext.Database.ExecuteSqlAsync($\"\"\"")] = 4,
        [("src/CaeManager.Infrastructure/EstadoMaterializado/ColaEstadoMaterializado.cs", "var fila = (await dbContext.Database.SqlQuery<ResumenColaEstado>($\"\"\"")] = 1,
        // Marca «recalculando» (PR 4b): lee sin cerrojo las raíces encoladas del Tenant de la conexión, bajo la RLS forzada.
        [("src/CaeManager.Infrastructure/EstadoMaterializado/LectorMarcaRecalculandoEstado.cs", "var entradas = await dbContext.Database.SqlQuery<EntradaColaEstado>($\"\"\"")] = 1,
        // Cambio de día (PR 5): la marca UltimoDiaProcesado del Tenant de la conexión, solo hacia delante, con el TenantId en
        // predicado explícito y bajo la RLS forzada. Es la única columna de VersionesEstadoTenant que la migración concede a
        // cae_app_runtime además de la versión; el ExecuteUpdate de EF lo prohíbe el trinquete del detector.
        [("src/CaeManager.Infrastructure/EstadoMaterializado/CambioDeDiaEstadoMaterializado.cs", "dbContext.Database.ExecuteSqlAsync($\"\"\"")] = 1,
        // El cotejo nocturno abre su foto REPEATABLE READ como solo lectura: texto fijo, sin parámetros.
        [("src/CaeManager.Infrastructure/EstadoMaterializado/CambioDeDiaEstadoMaterializado.cs", "await dbContext.Database.ExecuteSqlRawAsync(\"SET TRANSACTION READ ONLY\", ct);")] = 1,
        // La instantánea de lectura del bloqueo de respuestas sugeridas por buzón: misma sentencia fija, sin parámetros.
        [("src/CaeManager.Infrastructure/Persistence/InstantaneaDeLectura.cs", "await dbContext.Database.ExecuteSqlRawAsync(\"SET TRANSACTION READ ONLY\", ct);")] = 1,
        // Frescura del estado materializado (PR 11, diseño § 5.3): antes del COMMIT, en la propia transacción, el interceptor
        // de avisos lee app.tenant_id (texto fijo, sin parámetros ni datos de usuario) para descartar avisos de otro Tenant.
        // Es un interceptor de transacciones: no hay DbContext utilizable a mitad del COMMIT. Solo lee; no salta la RLS.
        [("src/CaeManager.Infrastructure/EstadoMaterializado/AvisoEstadoTrasConfirmarInterceptor.cs", "var comando = (transaction.Connection ?? throw new InvalidOperationException(\"La transacción no tiene conexión.\")).CreateCommand();")] = 1,
        // Incluye bajas: eliminar el generado no hace general a su renovación. Repone el Tenant propietario en la misma consulta, proyecta solo Ids y la RLS sigue aplicando.
        [("src/CaeManager.Application/Documentos/PaqueteDocumental/DocumentosHechosParaOtroCliente.cs", "documentosContext.Documentos.IgnoreQueryFilters()")] = 1,
        // Dentro del guardado de EF, en su conexión y transacción: quita el apunte por Tenant propietario y Clave parametrizados, bajo RLS, y lee el rol efectivo. No hay más sentencias.
        [("src/CaeManager.Infrastructure/Persistence/Interceptors/TomaDeArchivoApuntadoInterceptor.cs", "var comando = delLote.Connection!.CreateCommand();")] = 1,
        // Contratos de otro Tenant: función SECURITY DEFINER que exige contexto firmado con Tenant y usuario y filtra por participación. Devuelve un booleano; el Id va parametrizado y solo filtra.
        [("src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorContratosVinculadosTecEnBase.cs", "var bajas = await dbContext.Database.SqlQuery<bool>($\"SELECT s.\\\"CentroEliminado\\\" AS \\\"Value\\\" FROM app_inbound_tec_estado_centros() s WHERE s.\\\"ContratoAccesoId\\\" = {contratoAccesoId} AND s.\\\"OcupaPlazas\\\"\").ToListAsync(cancellationToken);")] = 1,
        // FOR UPDATE de la Asignación antes de releerla para retirarla: EF no expresa el bloqueo. Tenant propietario e Id parametrizados, bajo RLS; lo fija la prueba de B030.
        [("src/CaeManager.Infrastructure/Inbound/Persistence/DecisionesTenantTecRepository.cs", "await dbContext.Database.ExecuteSqlAsync(")] = 1,
    };

    /// <summary>
    /// Las tres capas que pueden hablar con la base de datos.
    ///
    /// <para>
    /// <c>CaeManager.Web</c> se añadió tras demostrar por mutación que su
    /// ausencia era un hueco real y no una acotación: cuatro ficheros de esa
    /// capa usan <c>CaeManagerDbContext</c> directamente, y uno de ellos es
    /// <c>CurrentUserService</c> —el que resuelve el rol efectivo dentro de un
    /// workspace—. Un <c>.IgnoreQueryFilters()</c> ahí es un bypass de
    /// aislamiento en el camino de autorización; compilaba y el ratchet pasaba
    /// en verde. Que hoy Web tenga cero usos no era una garantía: era una
    /// coincidencia no vigilada.
    /// </para>
    /// </summary>
    private static readonly string[] CarpetasEscaneadas =
    [
        "src/CaeManager.Application",
        "src/CaeManager.Infrastructure",
        "src/CaeManager.Web",
    ];

    /// <summary>
    /// El escaneo, compartido por los dos tests a propósito: el que vigila usos
    /// nuevos y el que comprueba que el escaneo sigue vivo tienen que mirar
    /// exactamente lo mismo, o el segundo dejaría de respaldar al primero.
    ///
    /// <para>
    /// Se incluyen los <c>.razor</c> —un bloque <c>@code</c> es C# igual que un
    /// code-behind— y se excluyen <c>obj/</c> y <c>bin/</c>, sin lo cual el C#
    /// que el compilador genera a partir de cada <c>.razor</c> contaría cada
    /// línea por duplicado.
    /// </para>
    /// </summary>
    private static IEnumerable<(string Ruta, string Archivo)> FuentesEscaneadas()
    {
        var raiz = RaizDelRepositorio();

        foreach (var carpeta in CarpetasEscaneadas)
        {
            var directorio = Path.Combine(raiz, carpeta.Replace('/', Path.DirectorySeparatorChar));

            var archivos = Directory
                .EnumerateFiles(directorio, "*", SearchOption.AllDirectories)
                .Where(a => a.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                            || a.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                .Where(a => !a.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                            && !a.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

            foreach (var archivo in archivos)
            {
                var rutaRelativa = Path.GetRelativePath(raiz, archivo).Replace(Path.DirectorySeparatorChar, '/');
                yield return (rutaRelativa, archivo);
            }
        }
    }

    private static Dictionary<(string Ruta, string Linea), int> EscanearUsos()
    {
        var apariciones = new Dictionary<(string Ruta, string Linea), int>();
        foreach (var (rutaRelativa, archivo) in FuentesEscaneadas())
        {
            foreach (var lineaCruda in File.ReadLines(archivo))
            {
                var linea = lineaCruda.Trim();
                if (!PatronSospechoso.IsMatch(linea)) continue;

                var entrada = (rutaRelativa, linea);
                apariciones[entrada] = apariciones.GetValueOrDefault(entrada) + 1;
            }
        }

        return apariciones;
    }

    [Fact]
    public void El_perfil_asignado_y_la_cola_de_identidad_conservan_los_parametros_y_el_filtro_del_Tenant()
    {
        var raiz = Path.Combine(RaizDelRepositorio(), "src/CaeManager.Infrastructure");
        var lector = File.ReadAllText(Path.Combine(raiz, "Inbound/Autorizacion/LecturaPerfilAsignadoEnBase.cs"));
        var metodos = CSharpSyntaxTree.ParseText(lector).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>();
        var lectura = metodos.Single(m => m.Identifier.ValueText == "LeerAsync");
        ConservaLecturaDePerfil(lectura).Should().BeTrue(
            "la función debe recibir una sola vez el contrato y el Trabajador incluso si RLS oculta el Tenant propietario");
        metodos.Single(m => m.Identifier.ValueText == "Mapear").ToString().Should().Contain(
            """builder.HasDbFunction(() => Perfil(default, default)).HasSchema("public").HasName("app_inbound_perfil_asignado")""");

        var propietario = Guid.NewGuid();
        var tenant = new TenantActualAmbiental { TenantId = propietario };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo_modelo").Options;
        using var contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
        var pendientes = ((IEvidenciasInboundQueryContext)contexto).PendientesDeIdentidad!;
        var sql = pendientes.ToQueryString();
        sql.Should().Contain(propietario.ToString()).And.Contain("public.\"ColaRevisionIdentidad\"")
            .And.MatchRegex(@"SELECT \w+\.""EvidenciaId""\s+FROM")
            .And.MatchRegex(@"WHERE \w+\.""TenantId"" = @\w+\s*$");
    }

    private static bool ConservaLecturaDePerfil(MethodDeclarationSyntax lectura)
    {
        var llamadas = lectura.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(i => i.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ToListAsync" })
            .ToArray();
        return llamadas.Length == 1 && SyntaxFactory.AreEquivalent(llamadas[0], SyntaxFactory.ParseExpression("""
            db.Tenants.Where(t => t.Id == db.TenantPropietarioId)
                .Select(t => (Guid?)t.Id).DefaultIfEmpty()
                .SelectMany(_ => Perfil(contratoId, trabajadorId)).ToListAsync(ct)
            """));
    }

    [Theory]
    [InlineData("Perfil(contratoId, trabajadorId)", "Perfil(trabajadorId, contratoId)")]
    [InlineData("Perfil(contratoId, trabajadorId)", "Perfil(contratoId, Guid.Empty)")]
    [InlineData(".DefaultIfEmpty()", "")]
    [InlineData(".Where(t => t.Id == db.TenantPropietarioId)", "")]
    public void Control_el_lector_de_perfil_detecta_parametros_alterados_y_cambios_de_cardinalidad(
        string original, string cambio)
    {
        var fuente = File.ReadAllText(Path.Combine(RaizDelRepositorio(),
            "src/CaeManager.Infrastructure/Inbound/Autorizacion/LecturaPerfilAsignadoEnBase.cs"));
        var lectura = CSharpSyntaxTree.ParseText(fuente.Replace(original, cambio, StringComparison.Ordinal))
            .GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "LeerAsync");
        ConservaLecturaDePerfil(lectura).Should().BeFalse();
    }

    [Fact]
    public void Los_bloqueos_del_alta_propia_solo_admiten_las_consultas_fijas_del_Tenant_propietario()
    {
        Comprobar("Operaciones/CatalogoIncorporacionCartera.cs", "RetenerAsync", "bloqueo",
        [
            """Bloqueo.Vinculos => SELECT "Id" AS "Value" FROM "DelegacionesTenant" WHERE "TenantClienteId" = {propietarioTenantId} AND "TenantConsultoraId" = {operadorTenantId} AND "Proposito" = 'OperadorExterno' ORDER BY "Id" FOR SHARE""",
            """Bloqueo.Operaciones => SELECT "Id" AS "Value" FROM "AsignacionesOperacion" WHERE "PropietarioTenantId" = {propietarioTenantId} AND "Servicio" = 'Inbound' ORDER BY "Id" FOR UPDATE""",
            """Bloqueo.Carteras => SELECT c."Id" AS "Value" FROM "AsignacionesCartera" c JOIN "AsignacionesOperacion" o ON o."Id" = c."AsignacionOperacionId" AND o."PropietarioTenantId" = c."PropietarioTenantId" WHERE c."PropietarioTenantId" = {propietarioTenantId} AND o."Servicio" = 'Inbound' ORDER BY c."Id" FOR SHARE OF c""",
            "_ => throw new ArgumentOutOfRangeException(nameof(bloqueo))"
        ]);
        Comprobar("Inbound/Persistence/RevalidacionInboundRepository.cs", "BloquearFilasAsync", "evidencias",
        [
            """false => SELECT "Id" AS "Value" FROM public."ContratosAcceso" WHERE "TenantId" = {tenantId} AND "Id" = ANY({contratos}) ORDER BY "Id" FOR UPDATE""",
            """true => SELECT "Id" AS "Value" FROM public."EvidenciasInbound" WHERE "TenantId" = {tenantId} AND "ContratoAccesoId" = ANY({contratos}) ORDER BY "Id" FOR SHARE"""
        ]);

        static void Comprobar(string ruta, string metodo, string selector, string[] permitidas)
        {
            var fuente = File.ReadAllText(Path.Combine(RaizDelRepositorio(), "src/CaeManager.Infrastructure", ruta));
            bool Admite(string texto)
            {
                var llamadas = CSharpSyntaxTree.ParseText(texto).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                    .Where(m => m.Identifier.ValueText == metodo).SelectMany(m => m.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    .Where(i => i.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SqlQuery" }).ToList();
                if (llamadas is not [var llamada] || llamada.ArgumentList.Arguments is not [{ Expression: SwitchExpressionSyntax seleccion }]
                    || seleccion.GoverningExpression.ToString() != selector)
                    return false;
                return seleccion.Arms.Select(rama =>
                {
                    var sql = rama.Expression is InterpolatedStringExpressionSyntax literal
                        ? string.Concat(literal.Contents.Select(c => c.ToString())).Trim()
                        : rama.Expression.ToString();
                    return Regex.Replace($"{rama.Pattern}{rama.WhenClause} => {sql}", @"\s+", " ");
                }).SequenceEqual(permitidas);
            }

            Admite(fuente).Should().BeTrue();
            Admite(fuente.Replace("FOR UPDATE", "FOR SHARE", StringComparison.Ordinal)).Should().BeFalse();
            Admite(fuente.Replace("WHERE ", "WHERE true OR ", StringComparison.Ordinal)).Should().BeFalse();
            Admite(fuente.Replace(selector + " switch", "consultaExterna ?? " + selector + " switch", StringComparison.Ordinal))
                .Should().BeFalse();
        }
    }

    [Fact]
    public void Las_asignaciones_confirmadas_solo_admiten_consultas_interpoladas_en_la_llamada()
    {
        var fuente = File.ReadAllText(Path.Combine(RaizDelRepositorio(),
            "src/CaeManager.Infrastructure/Persistence/CaeManagerDbContext.AsignacionesConfirmadas.cs"));

        static bool Admite(string texto)
        {
            var llamadas = CSharpSyntaxTree.ParseText(texto).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(i => i.Expression.ToString() == "Database.SqlQuery<AsignacionIndividualConfirmada>").ToArray();
            return llamadas is [var llamada]
                   && llamada.ArgumentList.Arguments is [{ Expression: SwitchExpressionSyntax seleccion }]
                   && seleccion.GoverningExpression.ToString() == "lote"
                   && seleccion.Arms.Count == 6
                   && seleccion.Arms.All(rama => rama.Expression is InterpolatedStringExpressionSyntax);
        }

        Admite(fuente).Should().BeTrue();
        Admite(fuente.Replace("lote switch", "consultaExterna ?? lote switch", StringComparison.Ordinal)).Should().BeFalse();
    }

    [Fact]
    public void El_SQL_de_B030_solo_se_permite_en_la_relectura_para_retirar()
    {
        var fuente = File.ReadAllText(Path.Combine(RaizDelRepositorio(),
            "src/CaeManager.Infrastructure/Inbound/Persistence/DecisionesTenantTecRepository.cs"));

        ContieneCerrojoDeRetirada(fuente).Should().BeTrue();
        foreach (var control in new[] { " AND \"Id\" = {asignacion.Id}", "FOR UPDATE",
                     "await dbContext.Database.", "await entrada.ReloadAsync(cancellationToken);" })
            ContieneCerrojoDeRetirada(fuente.Replace(control, "", StringComparison.Ordinal))
                .Should().BeFalse("falta {0}", control);
        const string recarga = "await entrada.ReloadAsync(cancellationToken);";
        ContieneCerrojoDeRetirada(fuente.Replace(recarga, "", StringComparison.Ordinal)
            .Replace("await dbContext.Database.", recarga + "\n        await dbContext.Database.", StringComparison.Ordinal))
            .Should().BeFalse("la recarga debe esperar al bloqueo");
        // La misma línea en otro método conservaría la ruta y el recuento de la lista.
        ContieneCerrojoDeRetirada(fuente.Replace("ReleerParaRetirarAsync", "OtroMetodoAsync", StringComparison.Ordinal))
            .Should().BeFalse();
        // RLS podría ocultar la pérdida del predicado en una prueba con datos del Tenant propietario activo.
        ContieneCerrojoDeRetirada(fuente.Replace("\"TenantId\" = {tenantId} AND ", "", StringComparison.Ordinal))
            .Should().BeFalse();
    }

    private static bool ContieneCerrojoDeRetirada(string fuente)
    {
        var llamadas = CSharpSyntaxTree.ParseText(fuente).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(i => i.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ExecuteSqlAsync" })
            .ToArray();
        if (llamadas is not [var llamada]
            || llamada.Parent is not AwaitExpressionSyntax { Parent: ExpressionStatementSyntax sentencia }
            || sentencia.Parent?.Parent is not MethodDeclarationSyntax metodo)
            return false;

        return metodo.Parent is ClassDeclarationSyntax { Identifier.ValueText: "DecisionesTenantTecRepository" }
               && metodo.Identifier.ValueText == "ReleerParaRetirarAsync"
               && llamada.Expression.ToString() == "dbContext.Database.ExecuteSqlAsync"
               && llamada.ArgumentList.Arguments.FirstOrDefault()?.Expression is InterpolatedStringExpressionSyntax sql
               && Regex.IsMatch(sql.ToString(), """WHERE "TenantId" = \{tenantId\} AND "Id" = \{asignacion.Id\}\s+FOR UPDATE""")
               && metodo.Body!.Statements.OfType<ExpressionStatementSyntax>().Any(s =>
                   s.SpanStart > sentencia.Span.End && s.Expression is AwaitExpressionSyntax espera
                   && espera.Expression.ToString() == "entrada.ReloadAsync(cancellationToken)");
    }

    [Fact]
    public void Ningun_uso_nuevo_de_IgnoreQueryFilters_o_sql_crudo_sin_lista_blanca()
    {
        var infractores = EscanearUsos()
            .Where(kv => kv.Value > UsosPermitidos.GetValueOrDefault(kv.Key))
            .Select(kv => $"{kv.Key.Ruta}: \"{kv.Key.Linea}\" ({kv.Value} apariciones, {UsosPermitidos.GetValueOrDefault(kv.Key)} permitidas)")
            .OrderBy(x => x)
            .ToList();

        string.Join("\n", infractores).Should().BeEmpty(
            "un uso nuevo de IgnoreQueryFilters()/SQL crudo tiene que ser una decisión deliberada y revisada " +
            "(el filtro global de tenant/borrado lógico es la primera línea de defensa multi-tenant, ver " +
            "Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md) — si el uso listado está justificado, añádelo (o sube el contador) en " +
            "UsosPermitidos en este mismo commit explicando por qué");
    }

    /// <summary>
    /// Guarda del propio ratchet: cada uso congelado tiene que seguir
    /// <b>observándose</b> donde la lista dice y las veces que dice.
    ///
    /// <para>
    /// Sustituye a una guarda que solo sumaba las entradas de la lista blanca y
    /// comprobaba que pasaban de diez. Prometía en su comentario detectar
    /// "carpeta movida, extensión de archivo distinta, regex roto" — y ninguna
    /// de esas tres cosas toca el diccionario, porque el diccionario es una
    /// constante del test. Demostrado por mutación: cambiar el patrón de
    /// búsqueda de <c>*.cs</c> a <c>*.csx</c> deja el escaneo sin un solo
    /// fichero, el test principal pasa en verde sobre un conjunto vacío y la
    /// guarda pasa también. Es el "falso vacío" exacto que decía impedir.
    /// </para>
    ///
    /// <para>
    /// La comprobación es de igualdad, no de mínimo, y eso congela el contrato
    /// en las dos direcciones: un uso que <i>desaparece</i> también cambia la
    /// lista de mecanismos que rodean a EF, y merece pasar por esta lista igual
    /// que uno que aparece. De paso hace imposible la entrada muerta —fichero
    /// renombrado, línea reformateada— que abriría un hueco en silencio.
    /// </para>
    /// </summary>
    [Fact]
    public void Cada_uso_congelado_sigue_observandose_donde_dice_la_lista()
    {
        var observado = EscanearUsos();

        var discrepancias = UsosPermitidos
            .Where(kv => observado.GetValueOrDefault(kv.Key) != kv.Value)
            .Select(kv => $"{kv.Key.Ruta}: \"{kv.Key.Linea}\" " +
                          $"(lista: {kv.Value}, observadas: {observado.GetValueOrDefault(kv.Key)})")
            .OrderBy(x => x)
            .ToList();

        string.Join(Environment.NewLine, discrepancias).Should().BeEmpty(
            "si una línea congelada ya no se observa, el escaneo dejó de mirar donde cree que mira —o el uso " +
            "se retiró sin actualizar la lista—; en ambos casos el ratchet principal estaría dando verde sobre " +
            "un conjunto más pequeño del que cree");
    }

    /// <summary>
    /// Control positivo del patrón, separado a propósito de la lista blanca:
    /// si una de estas formas deja de reconocerse, el trinquete principal
    /// daría verde sobre SQL crudo nuevo escrito con ella, y la guarda de
    /// igualdad no lo notaría mientras ninguna línea congelada use esa forma.
    /// </summary>
    [Theory]
    [InlineData("""await db.Database.ExecuteSqlRaw("DELETE FROM x");""")]
    [InlineData("""await db.Database.ExecuteSqlRawAsync("DELETE FROM x", ct);""")]
    [InlineData("""db.Database.ExecuteSqlInterpolated($"DELETE FROM x WHERE id = {id}");""")]
    [InlineData("""await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM x WHERE id = {id}", ct);""")]
    [InlineData("""db.Database.ExecuteSql($"DELETE FROM x WHERE id = {id}");""")]
    [InlineData("""await db.Database.ExecuteSqlAsync($"DELETE FROM x WHERE id = {id}", ct);""")]
    [InlineData("""db.Empresas.FromSql($"SELECT * FROM x WHERE id = {id}")""")]
    [InlineData("""db.Empresas.FromSqlRaw("SELECT * FROM x")""")]
    [InlineData("""db.Empresas.FromSqlInterpolated($"SELECT * FROM x WHERE id = {id}")""")]
    [InlineData("""db.Database.SqlQuery<Guid>($"SELECT id FROM x")""")]
    [InlineData("""db.Database.SqlQueryRaw<Guid>("SELECT id FROM x")""")]
    [InlineData("""db.Empresas.IgnoreQueryFilters()""")]
    [InlineData("""using var cmd = conexion.CreateCommand();""")]
    [InlineData("""using var cmd = new NpgsqlCommand(sql, conexion);""")]
    public void El_patron_reconoce_cada_variante_de_sql_crudo(string linea)
    {
        PatronSospechoso.IsMatch(linea).Should().BeTrue(
            "cada forma de SQL crudo de EF Core y ADO.NET tiene que pasar por la lista blanca");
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
