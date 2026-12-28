using System.Reflection;
using System.Text.RegularExpressions;
using CaeManager.Application.Common;
using FluentAssertions;
using MediatR;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Horizonte 2.5 (Project-Hydra-Negocio/MACRO_PLAN_2026-08-13.md § 2.5, regla 1): el código está
/// organizado por feature bajo <c>src/CaeManager.Application/&lt;Feature&gt;/</c>,
/// cada una dueña en principio de sus propias interfaces de persistencia
/// (<c>I*QueryContext</c> del lado de lectura en Application, <c>I*Repository</c>
/// del lado de escritura en Domain). En la práctica hay muchísimas referencias
/// cruzadas legítimas — sobre todo query handlers que componen una vista a
/// partir de varios contextos de lectura (p. ej. <c>ObtenerVisitasQueryHandler</c>
/// necesita Centros/Clientes/Documentos/TiposDocumento a la vez para pintar la
/// lista), y algunas menos frecuentes de un Command escribiendo directamente
/// en el repositorio de otra feature (p. ej. <c>Importacion</c>, que orquesta
/// la carga combinada de varios agregados en una sola transacción). Eliminar
/// ese acoplamiento es un refactor mucho mayor (Horizonte 2.2, retirada de
/// <c>PuertaAccesoDatos</c>) y está fuera de alcance aquí.
///
/// Esto es el ratchet: se congela el inventario real de hoy —obtenido con la
/// misma reflexión que hace este test, no a mano— como lista blanca explícita.
/// Cualquier referencia cruzada NUEVA que no esté ya en la lista hace fallar
/// el test con su nombre exacto, obligando a que la incorporación sea una
/// decisión deliberada (añadir la tupla aquí, en el mismo commit que la
/// introduce) en vez de un acoplamiento que se cuela sin que nadie lo note.
/// No se falla por entradas de la lista que ya no se usen (el objetivo es
/// impedir la regresión, no perseguir la limpieza de la lista).
/// </summary>
public class FronterasEntrePersistenciaDeFeaturesTests
{
    /// <summary>
    /// Los nombres con los que esta base llama a una interfaz de persistencia.
    ///
    /// <para>
    /// <c>Writer</c> se añadió tras comprobar que su ausencia no era teórica:
    /// <c>IAsignacionesOperativasWriter</c> es la persistencia de la feature
    /// <c>Operaciones</c> y <b>ocho</b> handlers de <c>Clientes</c> y
    /// <c>Tenants</c> dependían de ella (hoy, los de <c>Tenants</c>). Eran referencias cruzadas reales,
    /// sin entrada en la lista blanca y sin que el ratchet las viera, solo
    /// porque el nombre no terminaba en <c>Repository</c> ni en
    /// <c>QueryContext</c>.
    /// </para>
    /// </summary>
    private static readonly Regex NombreInterfazDePersistencia =
        new(@"^I.*(Repository|QueryContext|Writer)$", RegexOptions.Compiled);

    // Congelado desde el inventario real a 2026-08-14 (Horizonte 2.5). Cada
    // tupla es (feature del handler + nombre del handler, nombre de la
    // interfaz de persistencia ajena de la que depende).
    private static readonly HashSet<(string Handler, string Interfaz)> ReferenciasCruzadasPermitidas = new()
    {
        // Fila de auditoría de cada comprobación de una credencial de acceso físico (O0-1 del plan backend Inbound completo): una
        // lectura que deja su fila de auditoría, como las de credenciales y exportaciones, por el repositorio de las
        // lecturas auditadas de Domain/Auditoria (guarda solo esa fila y falla cerrado con cambios ajenos pendientes).
        ("AccesoFisico.ComprobarCredencialQueryHandler", "IRegistroAccesoDatoSensibleRepository"),
        // Rotación de la clave de firma de credenciales (O0-2): la fila de auditoría de plataforma la escribe el plano de
        // Plataforma, por su escritor propio (IPlataformaWriter), no la feature CredencialesAcceso.
        ("CredencialesAcceso.RotarClaveFirmaCredencialesCommandHandler", "IPlataformaWriter"),
        // El contacto de seguridad cuelga del Tenant beneficiario (decisión del propietario del 2026-10-26: no
        // existe la entidad Cliente comercial TALVEG), así que su entidad y su repositorio viven en Domain/Tenants;
        // la Feature ContactosSeguridad es solo la superficie de commands y queries sobre ese agregado.
        ("ContactosSeguridad.ProponerContactoSeguridadCommandHandler", "IContactoSeguridadTenantRepository"),
        ("ContactosSeguridad.ObtenerContactoSeguridadDeMiOrganizacionQueryHandler", "IContactoSeguridadTenantRepository"),
        ("ContactosSeguridad.ObtenerContactoSeguridadVigenteQueryHandler", "IContactoSeguridadTenantRepository"),
        // La concesión de una capacidad del Tenant (decisión D-3 del 2026-11-15) es del plano de Propiedad del Tenant:
        // su entidad y su repositorio viven en Domain/Tenants; la Feature CapacidadesTenant es su superficie.
        ("CapacidadesTenant.ConcederCapacidadTenantCommandHandler", "IConcesionCapacidadTenantRepository"),
        ("CapacidadesTenant.RevocarCapacidadTenantCommandHandler", "IConcesionCapacidadTenantRepository"),
        // Una solicitud de derechos del interesado puede señalar a un Trabajador de la cartera de quien la registra.
        ("DerechosInteresado.RegistrarSolicitudDerechoInteresadoCommandHandler", "ITrabajadorRepository"),
        // La Delegación y el Oficio del Trabajador son el catálogo de su Empresa (2026-10-18): el handler lee ese
        // catálogo para comprobar que lo elegido es de la Empresa del Trabajador.
        ("Trabajadores.FijarDelegacionEmpresaYOficioTrabajadorCommandHandler", "ICatalogoTrabajadoresEmpresaRepository"),
        ("Trabajadores.CrearTrabajadorCommandHandler", "ICatalogoTrabajadoresEmpresaRepository"),
        ("Trabajadores.EditarFichaTrabajadorCommandHandler", "ICatalogoTrabajadoresEmpresaRepository"),
        // Al restaurar, quita la Delegación o el Oficio que se eliminaron mientras el Trabajador estaba eliminado.
        ("Trabajadores.RestaurarTrabajadorCommandHandler", "ICatalogoTrabajadoresEmpresaRepository"),
        // La seguridad de acceso no se edita en el Tenant de plataforma: lo comprueba
        // AutoridadSeguridadAcceso con el catálogo de Tenants.
        ("Configuracion.ActualizarSeguridadAccesoCommandHandler", "ITenantsQueryContext"),
        ("Configuracion.ObtenerSeguridadAccesoQueryHandler", "ITenantsQueryContext"),
        // El plazo de conservación de los Documentos (decisión del 2026-11-18) pasa por la misma autoridad.
        ("Configuracion.FijarPlazoRetencionDocumentosCommandHandler", "ITenantsQueryContext"),
        ("TiposDocumento.FijarPlazoRetencionTipoDocumentoCommandHandler", "ITenantsQueryContext"),
        // Exportación completa en autoservicio (#2008): en cada solicitud y cada descarga,
        // AutoridadExportacionCompleta comprueba en el catálogo de Tenants que el Tenant en curso existe y no es el
        // de plataforma TALVEG, después de exigir el rol Administrador en la base. Solo lee; no escribe en Tenants.
        ("Exportacion.DescargarExportacionCompletaCommandHandler", "ITenantsQueryContext"),
        ("Exportacion.SolicitarExportacionCompletaCommandHandler", "ITenantsQueryContext"),
        // #2009, D-6: la aceptación contractual fuera del alta no la hace una cuenta del Tenant de plataforma
        // (Actor de Plataforma TALVEG); AceptanteFueraDelAlta lo comprueba con el catálogo de Tenants.
        ("Cumplimiento.AceptarDocumentosContractualesCommandHandler", "ITenantsQueryContext"),
        ("Cumplimiento.ObtenerAceptacionesContractualesPendientesQueryHandler", "ITenantsQueryContext"),
        // La lista de Tenants beneficiarios autorizados incluye la vía de
        // Operación (lote 0 del selector de Tenant beneficiario): lee los
        // catálogos de asignación a través del predicado único
        // TenantsBeneficiariosAutorizados, acotado al Tenant de origen.
        ("Tenants.ObtenerClientesAutorizadosQueryHandler", "IOperacionesQueryContext"),
        // El endpoint del logo del Tenant (lote 1) autoriza con ese mismo predicado
        // antes de leer la fila del Tenant pedido (invariante I2 e I11).
        ("Tenants.ObtenerLogoTenantQueryHandler", "IOperacionesQueryContext"),
        // /delegaciones rotula el rol que se ejerce (hallazgo 16, 2026-10-21) con el mismo
        // predicado de operación del Tenant entero que da el acceso (TenantsBeneficiariosAutorizados).
        ("Tenants.ObtenerDelegacionesQueryHandler", "IOperacionesQueryContext"),
        // La lectura de personas con cartera recorta con la regla común de Outbound
        // (EquipoDelOperadorCaeExterno.AlcanceDeLecturaAsync): Coordinador CAE y Consulta leen los
        // Tenants operados enteros, el universo de la vía sin cartera
        // (TenantsBeneficiariosAutorizados.OperacionesDelTenantEnteroDeLaOrganizacion), que pide
        // Asignaciones de Operación y Tenants.
        ("Usuarios.ObtenerPersonasConCarteraQueryHandler", "IOperacionesQueryContext"),
        ("Usuarios.ObtenerPersonasConCarteraQueryHandler", "ITenantsQueryContext"),
        // Ficha de Vehículo: valida la selección de Trabajadores del mismo Tenant propietario.
        ("Vehiculos.EditarFichaVehiculoCommandHandler", "ITrabajadoresQueryContext"),
        ("Alertas.ObtenerAlertasQueryHandler", "IAsignacionesQueryContext"),
        // Encargo de administración pleno (decisión del 2026-10-15): activar la IA por encargo
        // relee la fila del encargo pleno (vigente, del Tenant propietario activo) para guardar
        // su cláusula en la instrucción; no se da por buena la señal del rol efectivo.
        ("Cumplimiento.ActivarTratamientoIaPorEncargoCommandHandler", "IEncargosAdministracionQueryContext"),
        ("Alertas.ObtenerAlertasQueryHandler", "ICentrosQueryContext"),
        ("Alertas.ObtenerAlertasQueryHandler", "IClientesQueryContext"),
        ("Alertas.ObtenerAlertasQueryHandler", "IConfiguracionQueryContext"),
        ("Alertas.ObtenerAlertasQueryHandler", "IDocumentosQueryContext"),
        ("Alertas.ObtenerAlertasQueryHandler", "IEmpresasQueryContext"),
        // Voluntarios inactivos y requisitos de los eventos futuros o vigentes (tipo de contratación, 2026-10-16).
        ("Alertas.ObtenerAlertasQueryHandler", "IProyectosQueryContext"),
        ("Alertas.ObtenerAlertasQueryHandler", "IRequisitosEventoQueryContext"),
        ("Alertas.ObtenerAlertasQueryHandler", "ITiposDocumentoQueryContext"),
        ("Alertas.ObtenerAlertasQueryHandler", "ITrabajadoresQueryContext"),
        ("Alertas.ObtenerSugerenciasPreventivasQueryHandler", "IAsignacionesQueryContext"),
        ("Alertas.ObtenerSugerenciasPreventivasQueryHandler", "ICentrosQueryContext"),
        ("Alertas.ObtenerSugerenciasPreventivasQueryHandler", "ITrabajadoresQueryContext"),
        ("ApiKeys.GenerarClaveApiCommandHandler", "IDelegacionTenantRepository"),
        ("ApiKeys.ObtenerClavesApiQueryHandler", "ITenantsQueryContext"),
        ("ApiKeys.RevocarClaveApiCommandHandler", "IDelegacionTenantRepository"),
        ("Asignaciones.CrearAsignacionCommandHandler", "ICentrosQueryContext"),
        ("Asignaciones.CrearAsignacionCommandHandler", "ITrabajadoresQueryContext"),
        ("Asignaciones.CrearAsignacionesCommandHandler", "ICentrosQueryContext"),
        ("Asignaciones.CrearAsignacionesCommandHandler", "ITrabajadoresQueryContext"),
        // P1-X2: el acordeón no exige nada a un Centro sin gestión CAE (CentrosSinGestionCae).
        ("Asignaciones.ObtenerAsignacionesDocumentacionPorCentroQueryHandler", "ICentrosQueryContext"),
        ("Asignaciones.ObtenerAsignacionesDocumentacionPorCentroQueryHandler", "IConfiguracionQueryContext"),
        ("Asignaciones.ObtenerAsignacionesDocumentacionPorCentroQueryHandler", "IDocumentosQueryContext"),
        ("Asignaciones.ObtenerAsignacionesDocumentacionPorCentroQueryHandler", "ITiposDocumentoQueryContext"),
        ("Asignaciones.ObtenerAsignacionesDocumentacionPorCentroQueryHandler", "ITrabajadoresQueryContext"),
        // El lote de Subcontrata 360: el mismo cálculo que la consulta de un Centro (lo delega en ella), con sus mismos contextos.
        ("Asignaciones.ObtenerCumplimientoDeAsignacionesPorCentrosQueryHandler", "ICentrosQueryContext"),
        ("Asignaciones.ObtenerCumplimientoDeAsignacionesPorCentrosQueryHandler", "IConfiguracionQueryContext"),
        ("Asignaciones.ObtenerCumplimientoDeAsignacionesPorCentrosQueryHandler", "IDocumentosQueryContext"),
        ("Asignaciones.ObtenerCumplimientoDeAsignacionesPorCentrosQueryHandler", "ITiposDocumentoQueryContext"),
        ("Asignaciones.ObtenerCumplimientoDeAsignacionesPorCentrosQueryHandler", "ITrabajadoresQueryContext"),
        // El lote de Cliente 360 (varias Empresas empleadoras): el mismo cálculo, con los mismos contextos que el lote de arriba,
        // que ahora lo delega en este.
        ("Asignaciones.ObtenerCumplimientoDeAsignacionesPorCentrosYEmpresasQueryHandler", "ICentrosQueryContext"),
        ("Asignaciones.ObtenerCumplimientoDeAsignacionesPorCentrosYEmpresasQueryHandler", "IConfiguracionQueryContext"),
        ("Asignaciones.ObtenerCumplimientoDeAsignacionesPorCentrosYEmpresasQueryHandler", "IDocumentosQueryContext"),
        ("Asignaciones.ObtenerCumplimientoDeAsignacionesPorCentrosYEmpresasQueryHandler", "ITiposDocumentoQueryContext"),
        ("Asignaciones.ObtenerCumplimientoDeAsignacionesPorCentrosYEmpresasQueryHandler", "ITrabajadoresQueryContext"),
        ("Asignaciones.ObtenerAsignacionesQueryHandler", "ICentrosQueryContext"),
        ("Asignaciones.ObtenerAsignacionesQueryHandler", "IClientesQueryContext"),
        ("Asignaciones.ObtenerAsignacionesQueryHandler", "ITrabajadoresQueryContext"),
        ("Asignaciones.ObtenerDocumentosFaltantesParaAsignacionQueryHandler", "ICentrosQueryContext"),
        ("Asignaciones.ObtenerDocumentosFaltantesParaAsignacionQueryHandler", "ITrabajadoresQueryContext"),
        ("Asignaciones.ObtenerTrabajadoresVisitaSinAsignacionQueryHandler", "ITrabajadoresQueryContext"),
        ("Asignaciones.ObtenerTrabajadoresVisitaSinAsignacionQueryHandler", "IVisitasQueryContext"),
        // ObtenerAuditoriaQuery necesita saber si Cliente/Empresa/Centro/
        // Trabajador/Documento SIGUEN eliminados hoy (no solo lo que dice el
        // JSON histórico) para no ofrecer un "Restaurar" que el
        // Restaurar*Command de cada feature va a rechazar (defecto de Codex,
        // 2026-09-11) — la misma comprobación IgnoreQueryFilters()+TenantId
        // de esos Restaurar*Command, hecha en lote aquí en vez de por fila.
        ("Auditoria.ObtenerAuditoriaQueryHandler", "ICentrosQueryContext"),
        ("Auditoria.ObtenerAuditoriaQueryHandler", "IDocumentosQueryContext"),
        ("Auditoria.ObtenerAuditoriaQueryHandler", "IEmpresasQueryContext"),
        ("Auditoria.ObtenerAuditoriaQueryHandler", "IGestionesQueryContext"),
        ("Auditoria.ObtenerAuditoriaQueryHandler", "IProyectosQueryContext"),
        ("Auditoria.ObtenerAuditoriaQueryHandler", "ITrabajadoresQueryContext"),
        ("Auditoria.ObtenerAuditoriaQueryHandler", "IVehiculosQueryContext"),
        // La pantalla de accesos a documentos sensibles enseña el nombre del Tipo
        // de documento en vez del GUID (revisión UX pre-piloto 2026-09-28, D.1):
        // una lectura en lote por página, con los filtros normales de Documentos
        // (Tenant activo, sin dar de baja) y sin IgnoreQueryFilters().
        // La copia del certificado de aptitud se registra con el Id de su evidencia: el tipo sale de ella.
        ("Auditoria.ObtenerAccesosDocumentosSensiblesQueryHandler", "IDocumentosQueryContext"),
        ("Auditoria.ObtenerAccesosDocumentosSensiblesQueryHandler", "IEvidenciasInboundQueryContext"),
        ("Auditoria.ObtenerAccesosDocumentosSensiblesQueryHandler", "ITiposDocumentoQueryContext"),
        ("Bandeja.ObtenerBandejaGestorQueryHandler", "IConfiguracionQueryContext"),
        // Mismo ParametroSistema (horas de aviso de Visita) que la Bandeja de
        // arriba, leído una vez por Tenant dentro del fan-out de Mi trabajo Gen2.
        ("Bandeja.ObtenerMiTrabajoAgregadoQueryHandler", "IConfiguracionQueryContext"),
        // Razón social y EsPropia de la Empresa sujeto de las tareas de Mi trabajo
        // Gen2 (contrato § 14: «Documentación de empresa» / «Subcontrata · nombre»),
        // una consulta por Tenant dentro del mismo AmbitoTenantExplicito.
        ("Bandeja.ObtenerMiTrabajoAgregadoQueryHandler", "IEmpresasQueryContext"),
        ("Blindaje42.ObtenerBlindajeEmpresasDeClienteQueryHandler", "IEmpresasQueryContext"),
        ("Blindaje42.SolicitarCertificacionTgssCommandHandler", "IEmpresasQueryContext"),
        ("BusquedaGlobal.BuscarGlobalQueryHandler", "ICentrosQueryContext"),
        ("BusquedaGlobal.BuscarGlobalQueryHandler", "IClientesQueryContext"),
        ("BusquedaGlobal.BuscarGlobalQueryHandler", "IDocumentosQueryContext"),
        ("BusquedaGlobal.BuscarGlobalQueryHandler", "IEmpresasQueryContext"),
        ("BusquedaGlobal.BuscarGlobalQueryHandler", "IProyectosQueryContext"),
        ("BusquedaGlobal.BuscarGlobalQueryHandler", "ISubcontratasQueryContext"),
        ("BusquedaGlobal.BuscarGlobalQueryHandler", "ITiposDocumentoQueryContext"),
        ("BusquedaGlobal.BuscarGlobalQueryHandler", "ITrabajadoresQueryContext"),
        ("BusquedaGlobal.BuscarGlobalQueryHandler", "IVehiculosQueryContext"),
        // «N documentos vencen esta semana» de «Reclamar a {Empresa}» en la paleta: Documentos de la Empresa y de sus
        // Trabajadores en cartera, sin voluntarios inactivos (Proyectos), con las reglas de Documentos.Operativos().
        ("BusquedaGlobal.ContarVencenEstaSemanaDeEmpresaQueryHandler", "IDocumentosQueryContext"),
        ("BusquedaGlobal.ContarVencenEstaSemanaDeEmpresaQueryHandler", "IProyectosQueryContext"),
        ("BusquedaGlobal.ContarVencenEstaSemanaDeEmpresaQueryHandler", "ITrabajadoresQueryContext"),
        // La periodicidad de un Centro de Trabajo visible puede adelantar el vencimiento (VencimientosEnCentros, 2026-12-24).
        ("BusquedaGlobal.ContarVencenEstaSemanaDeEmpresaQueryHandler", "ITiposDocumentoQueryContext"),
        ("BusquedaGlobal.ContarVencenEstaSemanaDeEmpresaQueryHandler", "IAsignacionesQueryContext"),
        ("BusquedaGlobal.ContarVencenEstaSemanaDeEmpresaQueryHandler", "ICentrosQueryContext"),
        ("Calendario.ObtenerVencimientosMesQueryHandler", "IConfiguracionQueryContext"),
        ("Calendario.ObtenerVencimientosMesQueryHandler", "IDocumentosQueryContext"),
        ("Calendario.ObtenerVencimientosMesQueryHandler", "ITiposDocumentoQueryContext"),
        ("Calendario.ObtenerVencimientosMesQueryHandler", "ITrabajadoresQueryContext"),
        // El Mes compone la Empresa empleadora de cada vencimiento y su «Reclamar» con la regla de la Semana por Empresa; solo lee.
        ("Calendario.ObtenerVencimientosMesQueryHandler", "IEmpresasQueryContext"),
        // Y excluye de «Reclamar» a los voluntarios inactivos (ActividadVoluntarios), como la Semana; solo lee.
        ("Calendario.ObtenerVencimientosMesQueryHandler", "IProyectosQueryContext"),
        // Y solo ofrece «Reclamar» con la Asignación reclamable del lote (AsignacionesReclamables); solo lee.
        ("Calendario.ObtenerVencimientosMesQueryHandler", "IAsignacionesQueryContext"),
        ("Calendario.ObtenerVencimientosMesQueryHandler", "ICentrosQueryContext"),
        // Semana por Empresa compone vencimientos visibles y el historial de envío; no escribe fuera de Calendario.
        ("Calendario.ObtenerSemanaPorEmpresaQueryHandler", "IDocumentosQueryContext"),
        ("Calendario.ObtenerSemanaPorEmpresaQueryHandler", "IEmpresasQueryContext"),
        ("Calendario.ObtenerSemanaPorEmpresaQueryHandler", "ITrabajadoresQueryContext"),
        ("Calendario.ObtenerSemanaPorEmpresaQueryHandler", "IProyectosQueryContext"),
        ("Calendario.ObtenerSemanaPorEmpresaQueryHandler", "IReclamacionesQueryContext"),
        ("Calendario.ObtenerSemanaPorEmpresaQueryHandler", "ITiposDocumentoQueryContext"),
        ("Calendario.ObtenerSemanaPorEmpresaQueryHandler", "IAsignacionesQueryContext"),
        ("Calendario.ObtenerSemanaPorEmpresaQueryHandler", "ICentrosQueryContext"),
        ("Centros.CrearCanalGestionCommandHandler", "IProveedoresPlataformaCaeQueryContext"),
        ("Centros.CrearCentroCommandHandler", "IClientesQueryContext"),
        ("Centros.CrearCentroCommandHandler", "IEmpresasQueryContext"),
        ("Centros.EditarCanalGestionCommandHandler", "IProveedoresPlataformaCaeQueryContext"),
        // Issue 748: si la titular del Centro es la Empresa propia, renombrarlo o restaurarlo va bajo el candado de su alta.
        ("Centros.EditarCentroCommandHandler", "IEmpresasQueryContext"),
        ("Centros.RestaurarCentroCommandHandler", "IEmpresasQueryContext"),
        // Papel por Centro (2026-11-08): lee la Relación Empresarial que se ancla al Centro.
        ("Centros.EstablecerRelacionDeEntradaCentroCommandHandler", "IEmpresasQueryContext"),
        ("Centros.EliminarCentroCommandHandler", "IAsignacionRepository"),
        ("Centros.EliminarCentrosCommandHandler", "IAsignacionRepository"),
        ("Centros.EliminarDocumentacionRequeridaCentroCommandHandler", "ITipoDocumentoCentroRepository"),
        ("Centros.EstablecerDocumentacionRequeridaCentroCommandHandler", "ITipoDocumentoCentroRepository"),
        ("Centros.EstablecerDocumentacionRequeridaCentroCommandHandler", "ITiposDocumentoQueryContext"),
        ("Centros.ObtenerCanalesGestionDeCentroQueryHandler", "IProveedoresPlataformaCaeQueryContext"),
        ("Centros.ObtenerCentroPorIdQueryHandler", "IClientesQueryContext"),
        ("Centros.ObtenerCentroPorIdQueryHandler", "IEmpresasQueryContext"),
        ("Centros.ObtenerCentrosParaSelectorQueryHandler", "IClientesQueryContext"),
        ("Centros.ObtenerCentrosParaSelectorQueryHandler", "IEmpresasQueryContext"),
        ("Centros.ObtenerCentrosQueryHandler", "IClientesQueryContext"),
        ("Centros.ObtenerCentrosQueryHandler", "IEmpresasQueryContext"),
        // Opciones del filtro «Empresa» de /centros: las Empresas de los Centros visibles
        // (rediseño de listados, fase 1). Mismo par de contextos que ObtenerCentrosQueryHandler.
        ("Centros.ObtenerEmpresasDeCentrosVisiblesQueryHandler", "IEmpresasQueryContext"),
        ("Centros.ObtenerDocumentacionBloqueantePendienteQueryHandler", "IAsignacionesQueryContext"),
        ("Centros.ObtenerDocumentacionBloqueantePendienteQueryHandler", "IClientesQueryContext"),
        ("Centros.ObtenerDocumentacionBloqueantePendienteQueryHandler", "IDocumentosQueryContext"),
        ("Centros.ObtenerDocumentacionBloqueantePendienteQueryHandler", "IEmpresasQueryContext"),
        ("Centros.ObtenerDocumentacionBloqueantePendienteQueryHandler", "ITiposDocumentoQueryContext"),
        ("Centros.ObtenerDocumentacionBloqueantePendienteQueryHandler", "ITrabajadoresQueryContext"),
        ("Centros.ObtenerDocumentacionRequeridaDeCentroQueryHandler", "ITiposDocumentoQueryContext"),
        // La misma lectura que la de arriba, sobre todos los Centros del Cliente empresarial (Cliente 360, «Documentación»).
        ("Centros.ObtenerDocumentacionExigidaDeClienteQueryHandler", "ITiposDocumentoQueryContext"),
        ("Centros.ObtenerTrabajadoresAsignadosDeCentroQueryHandler", "IAsignacionesQueryContext"),
        ("Centros.ObtenerTrabajadoresAsignadosDeCentroQueryHandler", "IEmpresasQueryContext"),
        ("Centros.ObtenerTrabajadoresAsignadosDeCentroQueryHandler", "ISubcontratasQueryContext"),
        ("Centros.ObtenerTrabajadoresAsignadosDeCentroQueryHandler", "ITrabajadoresQueryContext"),
        // Quien entra en un Centro por un evento futuro o vigente (Proyecto de tipo Evento) figura sin Asignación (2026-10-15).
        ("Centros.ObtenerTrabajadoresAsignadosDeCentroQueryHandler", "IProyectosQueryContext"),
        // Documentación por Empresa empleadora en un Centro: Asignaciones activas, titulares visibles,
        // documentos operativos y umbrales. Requisitos y tolerancias reutilizan su lectura autorizada.
        ("Centros.ObtenerDocumentacionEmpresasDeCentroQueryHandler", "IAsignacionesQueryContext"),
        ("Centros.ObtenerDocumentacionEmpresasDeCentroQueryHandler", "ITrabajadoresQueryContext"),
        ("Centros.ObtenerDocumentacionEmpresasDeCentroQueryHandler", "IEmpresasQueryContext"),
        ("Centros.ObtenerDocumentacionEmpresasDeCentroQueryHandler", "IDocumentosQueryContext"),
        ("Centros.ObtenerDocumentacionEmpresasDeCentroQueryHandler", "IConfiguracionQueryContext"),
        // Vista «Vehículos» de Centro 360: los Vehículos los pide a ObtenerVehiculosConActividadDeCentroQuery (mismo
        // alcance); lee sus documentos operativos, el nombre de su tipo y los umbrales, y la Empresa contratista de cada
        // Subcontrata (Relación Empresarial vigente, Asignaciones activas del Centro y sus empleadoras).
        ("Centros.ObtenerDocumentacionVehiculosDeCentroQueryHandler", "IAsignacionesQueryContext"),
        ("Centros.ObtenerDocumentacionVehiculosDeCentroQueryHandler", "IConfiguracionQueryContext"),
        ("Centros.ObtenerDocumentacionVehiculosDeCentroQueryHandler", "IDocumentosQueryContext"),
        ("Centros.ObtenerDocumentacionVehiculosDeCentroQueryHandler", "IEmpresasQueryContext"),
        ("Centros.ObtenerDocumentacionVehiculosDeCentroQueryHandler", "ITiposDocumentoQueryContext"),
        ("Centros.ObtenerDocumentacionVehiculosDeCentroQueryHandler", "ITrabajadoresQueryContext"),

        ("Centros.ObtenerVehiculosConActividadDeCentroQueryHandler", "IAsignacionesQueryContext"),
        ("Centros.ObtenerVehiculosConActividadDeCentroQueryHandler", "IEmpresasQueryContext"),
        ("Centros.ObtenerVehiculosConActividadDeCentroQueryHandler", "ISubcontratasQueryContext"),
        ("Centros.ObtenerVehiculosConActividadDeCentroQueryHandler", "ITrabajadoresQueryContext"),
        ("Centros.ObtenerVehiculosConActividadDeCentroQueryHandler", "IVehiculosQueryContext"),
        // ── F3b: redirección de escritura de Cliente a Empresa ─────────────
        //
        // Desde la congelación (D2), "Cliente" es una Empresa contraparte
        // (Empresa.CrearComoCliente): los comandos de la feature Clientes
        // escriben/leen ahora directamente contra el repositorio y el
        // contexto de consulta de Empresas en vez de contra los suyos
        // propios, que se retiraron. Es cruce de feature deliberado, no un
        // acoplamiento colado — Cliente y Empresa comparten agregado físico
        // hasta F4.
        ("Clientes.CrearClienteCommandHandler", "IEmpresaRepository"),
        ("Clientes.EditarClienteCommandHandler", "IEmpresaRepository"),
        ("Clientes.EliminarClienteCommandHandler", "IEmpresaRepository"),
        ("Clientes.EliminarClientesCommandHandler", "IEmpresaRepository"),
        ("Clientes.ReasignarEjecutivoClienteCommandHandler", "IEmpresaRepository"),
        ("Clientes.RestaurarClienteCommandHandler", "IEmpresasQueryContext"),
        ("Clientes.ObtenerCentrosDeClienteQueryHandler", "ICentrosQueryContext"),
        ("Clientes.ObtenerCentrosDeClienteQueryHandler", "IEmpresasQueryContext"),
        ("Clientes.ObtenerClientesQueryHandler", "ICentrosQueryContext"),
        ("Clientes.ObtenerClientesQueryHandler", "IContactosAgendaQueryContext"),
        ("Clientes.ObtenerEmpresasDeClienteQueryHandler", "IEmpresasQueryContext"),
        ("Clientes.ObtenerResumenClienteQueryHandler", "IAsignacionesQueryContext"),
        ("Clientes.ObtenerResumenClienteQueryHandler", "ICentrosQueryContext"),
        // F4.2b: repuntado a RelacionesEmpresariales — ya no depende de
        // ISubcontratasQueryContext en absoluto.
        ("Clientes.ObtenerSubcontratasDeClienteQueryHandler", "IEmpresasQueryContext"),
        // Plataforma CAE de Cliente 360 (2026-10-18): la plataforma es del Cliente empresarial y el acceso
        // de cada Empresa proveedora, las dos tablas viven en Empresas; el Cliente empresarial es una Empresa.
        ("Clientes.GuardarAccesoPlataformaCaeCommandHandler", "IEmpresasQueryContext"),
        ("Clientes.GuardarAccesoPlataformaCaeCommandHandler", "IPlataformaCaeClienteEmpresarialRepository"),
        ("Clientes.GuardarPlataformaCaeClienteCommandHandler", "IEmpresaRepository"),
        // Comprueba que la Empresa es hoy Cliente empresarial (Relación Empresarial vigente).
        ("Clientes.GuardarPlataformaCaeClienteCommandHandler", "IEmpresasQueryContext"),
        ("Clientes.GuardarPlataformaCaeClienteCommandHandler", "IPlataformaCaeClienteEmpresarialRepository"),
        ("Clientes.ObtenerAccesosPlataformaCaeClienteQueryHandler", "IEmpresasQueryContext"),
        ("Clientes.ObtenerPlataformaCaeClienteQueryHandler", "IEmpresasQueryContext"),
        // Plataformas CAE de los Centros del Cliente empresarial, para que la caja no diga «sin plataforma» si sus Centros la tienen.
        ("Clientes.ObtenerPlataformaCaeClienteQueryHandler", "ICentrosQueryContext"),
        ("Clientes.ObtenerPlataformaCaeClienteQueryHandler", "IProveedoresPlataformaCaeQueryContext"),
        ("Clientes.RevelarContrasenaAccesoPlataformaCaeQueryHandler", "IEmpresasQueryContext"),
        ("Clientes.ReasignarEjecutivoClienteCommandHandler", "IConfiguracionIaDocumentoClienteRepository"),
        ("Clientes.ReasignarEjecutivoClienteCommandHandler", "INotificacionUsuarioRepository"),
        // F3b-Subcontrata: mismo motivo que Cliente arriba — "Subcontrata" es
        // ahora una Empresa contraparte (Empresa.CrearComoSubcontrata), y los
        // comandos de la feature Subcontratas escriben/leen contra el
        // repositorio de Empresas en vez del suyo propio, retirado.
        ("Subcontratas.CrearSubcontrataCommandHandler", "IEmpresaRepository"),
        ("Subcontratas.EditarSubcontrataCommandHandler", "IEmpresaRepository"),
        ("Subcontratas.EliminarSubcontrataCommandHandler", "IEmpresaRepository"),
        ("Subcontratas.EliminarSubcontratasCommandHandler", "IEmpresaRepository"),
        ("Subcontratas.RestaurarSubcontrataCommandHandler", "IEmpresasQueryContext"),
        ("Subcontratas.CambiarNivelServicioSubcontrataCommandHandler", "IEmpresaRepository"),
        ("Subcontratas.GuardarCredencialAccesoSubcontrataCommandHandler", "IEmpresaRepository"),
        // «Nota interna» de Subcontrata 360: escribe Empresa.Notas, por el mismo motivo que sus vecinos.
        ("Subcontratas.GuardarNotaInternaSubcontrataCommandHandler", "IEmpresaRepository"),
        ("Subcontratas.RegistrarVerificacionExternaSubcontrataCommandHandler", "IEmpresaRepository"),
        // F3b-Subcontrata: el detalle de Subcontrata (RazonSocial/Cif/NivelServicio)
        // ahora vive en Empresas; ISubcontratasQueryContext se conserva en este
        // handler solo por SubcontratasClientes/SubcontratasEmpresas.
        ("Subcontratas.ObtenerSubcontrataPorIdQueryHandler", "IEmpresasQueryContext"),
        // F3b-Subcontrata (revisión adversaria, 2026-08-26): adelantadas por
        // evidencia real, no por reclasificación — ver
        // Project-Hydra-Negocio/tecnico/f3b-subcontrata-obtenersubcontratasquery-adelantada-2026-08-26.md
        // y Project-Hydra-Negocio/tecnico/f3b-subcontrata-selector-adelantado-2026-08-26.md.
        ("Subcontratas.ObtenerSubcontratasQueryHandler", "IEmpresasQueryContext"),
        // La identidad del listado muestra los Trabajadores de la Empresa subcontratista:
        // recuento y ventana salen de la misma lectura, acotada por su ámbito efectivo y por RLS.
        ("Subcontratas.ObtenerSubcontratasQueryHandler", "ITrabajadoresQueryContext"),
        ("Subcontratas.ObtenerSubcontratasParaSelectorQueryHandler", "IEmpresasQueryContext"),
        // Comercial (Horizonte 1.7, "Billing mínimo viable") opera
        // directamente sobre el agregado Tenant (EstadoComercial,
        // StripeCustomerId/SubscriptionId) — mismo motivo que ApiKeys arriba:
        // no tiene sentido una feature de "billing" con su propio
        // repositorio de Tenant en paralelo al de Tenants.
        ("Comercial.ActualizarEstadoComercialTenantCommandHandler", "ITenantsQueryContext"),
        ("Comercial.CambiarAddOnSubidaAutomaticaCommandHandler", "ITenantsQueryContext"),
        ("Comercial.ObtenerEstadoComercialTenantsQueryHandler", "ITenantsQueryContext"),
        ("Comercial.RegistrarSuscripcionTenantCommandHandler", "ITenantsQueryContext"),
        // #2010, D-7: la objeción a un subencargado la registra el Administrador del Tenant propietario,
        // nunca el Tenant de Plataforma; el handler solo lee Tenant.EsPlataforma del Tenant de la sesión
        // para rechazarlo (AutorizacionSubencargados).
        ("Cumplimiento.ObjetarSubencargadoCommandHandler", "ITenantsQueryContext"),
        // Línea Inbound (B-04a): solo comprueba que el Tenant beneficiario existe y no es el de plataforma antes de
        // contratarle el Producto Contratado. No escribe en Tenants.
        ("Comercial.ContratarLineaInboundCommandHandler", "ITenantsQueryContext"),
        ("Comunicaciones.ActualizarDocumentoDesdeAdjuntoCommandHandler", "IDocumentosQueryContext"),
        // Aprobar y descartar guardan antes de enviar: la puerta comprueba ya ahí, con lo guardado, de qué Cliente
        // empresarial es el buzón, como los demás handlers de envío. Solo lee.
        ("Comunicaciones.AprobarRecordatorioConversacionCommandHandler", "IConexionIntegracionRepository"),
        // Rellena variables con los sujetos y la visita del hilo; solo lee otras features.
        ("Comunicaciones.RellenoMacroRespuesta", "ICentrosQueryContext"),
        ("Comunicaciones.RellenoMacroRespuesta", "IEmpresasQueryContext"),
        ("Comunicaciones.RellenoMacroRespuesta", "ITrabajadoresQueryContext"),
        ("Comunicaciones.RellenoMacroRespuesta", "IVisitasQueryContext"),
        ("Comunicaciones.AsignarClienteConversacionCommandHandler", "IEmpresaRepository"),
        ("Comunicaciones.CrearMacroCommandHandler", "IEmpresaRepository"),
        ("Comunicaciones.DetectarActualizacionDocumentoDesdeAdjuntoQueryHandler", "IEmpresasQueryContext"),
        ("Comunicaciones.DetectarActualizacionDocumentoDesdeAdjuntoQueryHandler", "ITiposDocumentoQueryContext"),
        ("Comunicaciones.DetectarActualizacionDocumentoDesdeAdjuntoQueryHandler", "ITrabajadoresQueryContext"),
        ("Comunicaciones.EditarMacroCommandHandler", "IEmpresaRepository"),
        // Los Documentos vigentes entre los que se elige cuál renueva el adjunto: la misma lectura que el alta, solo para enseñarlos.
        ("Comunicaciones.ObtenerDocumentosARenovarDesdeAdjuntoQueryHandler", "IDocumentosQueryContext"),
        // Lectura de adjuntos por Vega (DN-K), extraída de F-05: tipo y dueño por DNI o CIF; solo lee otras features.
        ("Comunicaciones.LectorVegaAdjunto", "IEmpresasQueryContext"),
        ("Comunicaciones.LectorVegaAdjunto", "ITiposDocumentoQueryContext"),
        ("Comunicaciones.LectorVegaAdjunto", "ITrabajadoresQueryContext"),
        ("Comunicaciones.EnviarMensajeNuevoCommandHandler", "IConexionIntegracionRepository"),
        // Comprueba que destino y tipo existan en el Tenant; solo lee otras features.
        ("Comunicaciones.FijarDestinoAdjuntoCommandHandler", "IEmpresasQueryContext"),
        ("Comunicaciones.FijarDestinoAdjuntoCommandHandler", "ITiposDocumentoQueryContext"),
        ("Comunicaciones.FijarDestinoAdjuntoCommandHandler", "ITrabajadoresQueryContext"),
        ("Comunicaciones.MigrarConversacionACorreoCommandHandler", "IConexionIntegracionRepository"),
        ("Comunicaciones.MigrarConversacionACorreoCommandHandler", "IIntegracionesQueryContext"),
        // Alerta crítica (Z5-1, 2026-10-23): «Registrar incidencia» ata la alerta a la Incidencia que acaba de crearse y el Deshacer
        // la elimina, devuelve la alerta a Pendiente y retira los avisos «derivado» en una sola transacción; por eso los dos
        // handlers leen la Incidencia (con su alcance de gestión) y el Deshacer marca como leídas las NotificacionUsuario.
        ("Comunicaciones.DeshacerDerivacionAlertaCriticaCommandHandler", "IIncidenciaRepository"),
        ("Comunicaciones.DeshacerDerivacionAlertaCriticaCommandHandler", "INotificacionUsuarioRepository"),
        ("Comunicaciones.ResolverAlertaCriticaCommandHandler", "IIncidenciaRepository"),
        ("Comunicaciones.ObtenerBorradorPedirPrioridadQueryHandler", "IAsignacionesQueryContext"),
        ("Comunicaciones.ObtenerBorradorPedirPrioridadQueryHandler", "ICentrosQueryContext"),
        ("Comunicaciones.ObtenerBorradorPedirPrioridadQueryHandler", "IEmpresasQueryContext"),
        ("Comunicaciones.ObtenerBorradorPedirPrioridadQueryHandler", "IIntegracionesQueryContext"),
        ("Comunicaciones.ObtenerBorradorPedirPrioridadQueryHandler", "ISubcontratasQueryContext"),
        ("Comunicaciones.ObtenerBorradorPedirPrioridadQueryHandler", "ITiposDocumentoQueryContext"),
        ("Comunicaciones.ObtenerBorradorPedirPrioridadQueryHandler", "ITrabajadoresQueryContext"),
        // La tabla de Buzones cuenta las conversaciones abiertas de cada buzón y su último correo con la regla de
        // visibilidad de la bandeja (ConversacionesVisibles), que consulta la conexión de integración para los buzones
        // personales: la misma lectura que ya hace la bandeja, sin ampliar lo visible.
        ("Comunicaciones.ObtenerActividadBuzonesQueryHandler", "IIntegracionesQueryContext"),
        // Buzones por Empresa gestionada (D-6 b, L-55, PR-S5): la entrada y la lectura por Tenant de la vista unificada
        // (Operaciones y Tenants) y, dentro del ámbito de cada Tenant, el mismo listado de buzones que Integraciones
        // (ConexionesIntegracion y la razón social de la Empresa a la que enruta). Solo lectura.
        ("Comunicaciones.ObtenerBuzonesVistaUnificadaQueryHandler", "IEmpresasQueryContext"),
        ("Comunicaciones.ObtenerBuzonesVistaUnificadaQueryHandler", "IIntegracionesQueryContext"),
        ("Comunicaciones.ObtenerBuzonesVistaUnificadaQueryHandler", "IOperacionesQueryContext"),
        ("Comunicaciones.ObtenerBuzonesVistaUnificadaQueryHandler", "ITenantsQueryContext"),
        // La búsqueda de la bandeja encuentra por el nombre del Centro ligado a la conversación: lee Centros, las
        // Gestiones nacidas de un mensaje del hilo y las Visitas creadas desde él, siempre como semi-join dentro de la
        // misma consulta y sumado con AND a la regla de visibilidad (que no cambia).
        ("Comunicaciones.ObtenerConversacionesQueryHandler", "ICentrosQueryContext"),
        ("Comunicaciones.ObtenerConversacionesQueryHandler", "IClientesQueryContext"),
        ("Comunicaciones.ObtenerConversacionesQueryHandler", "IGestionesQueryContext"),
        ("Comunicaciones.ObtenerConversacionesQueryHandler", "IIntegracionesQueryContext"),
        ("Comunicaciones.ObtenerConversacionesQueryHandler", "IVisitasQueryContext"),
        ("Comunicaciones.ObtenerConversacionesDeCentroQueryHandler", "ICentrosQueryContext"),
        ("Comunicaciones.ObtenerConversacionesDeCentroQueryHandler", "IGestionesQueryContext"),
        ("Comunicaciones.ObtenerConversacionesDeCentroQueryHandler", "IIntegracionesQueryContext"),
        ("Comunicaciones.ObtenerConversacionesDeCentroQueryHandler", "IVisitasQueryContext"),
        // Vista unificada entre Tenants (D-6 b, R-3, 2026-11-20): el buzón de cada fila y la regla del buzón personal
        // (Integraciones), y el conjunto de la vista y su re-comprobación por Tenant (Operaciones y Tenants).
        ("Comunicaciones.ObtenerConversacionesUnificadasQueryHandler", "IIntegracionesQueryContext"),
        ("Comunicaciones.ObtenerConversacionesUnificadasQueryHandler", "IOperacionesQueryContext"),
        ("Comunicaciones.ObtenerConversacionesUnificadasQueryHandler", "ITenantsQueryContext"),
        // «Qué hay que hacer» (GD-21) lee el mensaje de origen de una Gestión que el listado de Gestiones ya ha dado por
        // visible: el listado no lo proyecta, porque quien ve la Gestión puede no poder abrir su conversación. Solo lectura.
        ("Comunicaciones.ObtenerQueHayQueHacerQueryHandler", "IGestionesQueryContext"),
        ("Comunicaciones.ObtenerConversacionPorIdQueryHandler", "ICentrosQueryContext"),
        ("Comunicaciones.ObtenerConversacionPorIdQueryHandler", "IClientesQueryContext"),
        ("Comunicaciones.ObtenerConversacionPorIdQueryHandler", "IDocumentosQueryContext"),
        ("Comunicaciones.ObtenerConversacionPorIdQueryHandler", "IEmpresasQueryContext"),
        ("Comunicaciones.ObtenerConversacionPorIdQueryHandler", "IReclamacionesQueryContext"),
        ("Comunicaciones.ObtenerConversacionPorIdQueryHandler", "ITiposDocumentoQueryContext"),
        ("Comunicaciones.ObtenerConversacionPorIdQueryHandler", "ITrabajadoresQueryContext"),
        ("Comunicaciones.ObtenerConversacionPorIdQueryHandler", "IVisitasQueryContext"),
        ("Comunicaciones.ObtenerFormatosRequeridosCentroQueryHandler", "ICentrosQueryContext"),
        ("Comunicaciones.ObtenerFormatosRequeridosCentroQueryHandler", "ITiposDocumentoQueryContext"),
        ("Comunicaciones.ObtenerMacrosQueryHandler", "IClientesQueryContext"),
        ("Comunicaciones.ObtenerMensajesBuzonPersonalQueryHandler", "IIntegracionesQueryContext"),
        ("Comunicaciones.ObtenerMensajesBuzonPersonalQueryHandler", "IProveedoresPlataformaCaeQueryContext"),
        ("Comunicaciones.ObtenerRepartoAdjuntosQueryHandler", "IDocumentosQueryContext"),
        ("Comunicaciones.ObtenerRepartoAdjuntosQueryHandler", "IProyectosQueryContext"),
        ("Comunicaciones.ObtenerSugerenciasVisitaCorreoPendientesQueryHandler", "ICentrosQueryContext"),
        ("Comunicaciones.ObtenerSugerenciasVisitaCorreoPendientesQueryHandler", "IClientesQueryContext"),
        // Las sugerencias de Visita leen las conexiones de Integraciones para exigir que el buzón de origen exista y sea visible.
        ("Comunicaciones.ObtenerSugerenciasVisitaCorreoPendientesQueryHandler", "IIntegracionesQueryContext"),
        // Selector de la vista unificada (D-6 b, R-4, 2026-11-20): las mismas tres que la lista unificada, porque cuenta
        // por la misma entrada y la misma lectura por Tenant (EntradaVistaUnificada).
        ("Comunicaciones.ObtenerTenantsBeneficiariosVistaUnificadaQueryHandler", "IIntegracionesQueryContext"),
        ("Comunicaciones.ObtenerTenantsBeneficiariosVistaUnificadaQueryHandler", "IOperacionesQueryContext"),
        // Lee del buzón a qué direcciones pide el correo que se responda: pasa por la puerta del envío, que comprueba el buzón. Solo lee.
        ("Comunicaciones.ObtenerDireccionesDeRespuestaQueryHandler", "IConexionIntegracionRepository"),
        ("Comunicaciones.ObtenerTenantsBeneficiariosVistaUnificadaQueryHandler", "ITenantsQueryContext"),
        ("Comunicaciones.PedirPrioridadValidacionCommandHandler", "ICentrosQueryContext"),
        ("Comunicaciones.PedirPrioridadValidacionCommandHandler", "IIntegracionesQueryContext"),
        ("Comunicaciones.ResponderConversacionCommandHandler", "IConexionIntegracionRepository"),
        ("Comunicaciones.ResponderConversacionWhatsAppCommandHandler", "IConexionIntegracionRepository"),
        ("Comunicaciones.ResponderConversacionWhatsAppCommandHandler", "ILineaWhatsAppRepository"),
        ("Contactos.GuardarContactoAgendaCommandHandler", "ITiposDocumentoQueryContext"),
        ("Contactos.ObtenerAgendaContactosQueryHandler", "ITiposDocumentoQueryContext"),
        // REC-035 (HO-035-02): el Administrador de plataforma registra la
        // instrucción sobre un Tenant propietario elegido de la lista
        // completa de tenants — mismo criterio que ApiKeys.GenerarClaveApiCommandHandler
        // arriba, que también depende de ITenantsQueryContext para resolver
        // el tenant objetivo fuera de su propia feature.
        ("Cumplimiento.RegistrarInstruccionTratamientoIaTenantPropietarioCommandHandler", "ITenantsQueryContext"),
        ("Dashboard.GuardarPreferenciaDashboardCommandHandler", "IPreferenciaDashboardUsuarioRepository"),
        // Horizonte 2.7: CalcularFacturacionEstimadaAsync pasó de despachar
        // ObtenerResumenFacturacionQuery por Mediator (la dependencia cruzada
        // quedaba oculta dentro de ese handler) a inyectar directamente los
        // QueryContext que necesita para calcular los 7 ConceptoFacturable
        // agrupados por cliente en una sola consulta — el fix real del N+1,
        // no un acoplamiento nuevo: la composición cruzada ya existía, solo
        // se hizo visible en el constructor en vez de estar un salto de
        // Mediator más lejos.
        ("Dashboard.ObtenerCatalogoKpisQueryHandler", "IAsignacionesQueryContext"),
        // Cumplimiento del Tenant beneficiario en contexto Empresa, medido como /empresas: Empresas propias, Centros de sus Asignaciones activas.
        ("Dashboard.ObtenerCumplimientoExigidoTenantQueryHandler", "IAsignacionesQueryContext"),
        ("Dashboard.ObtenerCumplimientoExigidoTenantQueryHandler", "IEmpresasQueryContext"),
        ("Dashboard.ObtenerCumplimientoExigidoTenantQueryHandler", "ITrabajadoresQueryContext"),
        ("Dashboard.ObtenerCatalogoKpisQueryHandler", "ICentrosQueryContext"),
        ("Dashboard.ObtenerCatalogoKpisQueryHandler", "IConfiguracionQueryContext"),
        ("Dashboard.ObtenerCatalogoKpisQueryHandler", "IDocumentosIaQueryContext"),
        ("Dashboard.ObtenerCatalogoKpisQueryHandler", "IDocumentosQueryContext"),
        ("Dashboard.ObtenerCatalogoKpisQueryHandler", "IFacturacionQueryContext"),
        ("Dashboard.ObtenerCatalogoKpisQueryHandler", "IIncidenciasQueryContext"),
        ("Dashboard.ObtenerCatalogoKpisQueryHandler", "IProyectosQueryContext"),
        ("Dashboard.ObtenerCatalogoKpisQueryHandler", "ITrabajadoresQueryContext"),
        ("Dashboard.ObtenerCatalogoKpisQueryHandler", "IVisitasQueryContext"),
        // Cuadro de dirección (incremento 2): recuentos del mes por Tenant beneficiario.
        ("Dashboard.ObtenerCuadroDireccionQueryHandler", "ICentrosQueryContext"),
        ("Dashboard.ObtenerCuadroDireccionQueryHandler", "IComunicacionesQueryContext"),
        ("Dashboard.ObtenerCuadroDireccionQueryHandler", "IDocumentosQueryContext"),
        ("Dashboard.ObtenerCuadroDireccionQueryHandler", "IReclamacionesQueryContext"),
        ("Dashboard.ObtenerCuadroDireccionQueryHandler", "ITrabajadoresQueryContext"),
        ("Dashboard.ObtenerCuadroDireccionQueryHandler", "IGestionesQueryContext"),
        // Obras nuevas y Centros nuevos por Cliente empresarial del mes (decisión de Chris, 2026-10-20).
        ("Dashboard.ObtenerCuadroDireccionQueryHandler", "IProyectosQueryContext"),
        ("Dashboard.ObtenerCuadroDireccionQueryHandler", "IEmpresasQueryContext"),
        // Visitas de Trabajador extranjero del mes: unidades de la tarifa del Operador CAE (decisión de Chris, 2026-10-20).
        ("Dashboard.ObtenerCuadroDireccionQueryHandler", "IVisitasQueryContext"),
        // Solo comprueba que el Operador CAE opera hoy al Tenant beneficiario antes de fijarle una tarifa.
        ("Dashboard.FijarTarifasOperadorCaeCommandHandler", "IOperacionesQueryContext"),
        // Y que esa operación sigue amparada por su DelegacionTenant de origen (AmparoDeOrigen).
        ("Dashboard.FijarTarifasOperadorCaeCommandHandler", "ITenantsQueryContext"),
        // Acota la valoración del Operador CAE a la vigencia de su Asignación de Operación en cada mes.
        ("Dashboard.ObtenerSerieCuadroDireccionQueryHandler", "IOperacionesQueryContext"),
        ("Dashboard.ObtenerFacturacionOperadorCaeQueryHandler", "IOperacionesQueryContext"),
        ("Dashboard.ObtenerEmpresasGestionadasDelMesQueryHandler", "IOperacionesQueryContext"),
        // Serie y Comunicaciones del Cuadro de dirección: conversaciones del mes.
        ("Dashboard.ObtenerComunicacionesCuadroDireccionQueryHandler", "IComunicacionesQueryContext"),
        ("Dashboard.ObtenerGestionesPorDiaCuadroDireccionQueryHandler", "IGestionesQueryContext"),
        // Exportación de Trabajadores extranjeros del mes (decisión de Chris, 2026-10-20): cada fila junta la asignación
        // a la Visita, el Trabajador, el Centro, las razones sociales y, para las asignaciones antiguas, su alta auditada.
        ("Dashboard.ObtenerExtranjerosDelMesQueryHandler", "IAuditoriaQueryContext"),
        ("Dashboard.ObtenerExtranjerosDelMesQueryHandler", "ICentrosQueryContext"),
        ("Dashboard.ObtenerExtranjerosDelMesQueryHandler", "IEmpresasQueryContext"),
        ("Dashboard.ObtenerExtranjerosDelMesQueryHandler", "ITrabajadoresQueryContext"),
        ("Dashboard.ObtenerExtranjerosDelMesQueryHandler", "IVisitasQueryContext"),
        ("Dashboard.ObtenerEstadisticasAprobacionDocumentoQueryHandler", "IDocumentosQueryContext"),
        ("Dashboard.ObtenerKpisBpoQueryHandler", "IClientesQueryContext"),
        ("Dashboard.ObtenerKpisBpoQueryHandler", "IComunicacionesQueryContext"),
        ("Dashboard.ObtenerKpisBpoQueryHandler", "IConfiguracionQueryContext"),
        ("Dashboard.ObtenerKpisBpoQueryHandler", "ITelemetriaQueryContext"),
        ("Dashboard.ObtenerKpisBpoQueryHandler", "IVisitasQueryContext"),
        ("Dashboard.ObtenerKpisDashboardQueryHandler", "IAsignacionesQueryContext"),
        ("Dashboard.ObtenerKpisDashboardQueryHandler", "ICentrosQueryContext"),
        ("Dashboard.ObtenerKpisDashboardQueryHandler", "IConfiguracionQueryContext"),
        ("Dashboard.ObtenerKpisDashboardQueryHandler", "IDocumentosQueryContext"),
        ("Dashboard.ObtenerKpisDashboardQueryHandler", "IEmpresasQueryContext"),
        ("Dashboard.ObtenerKpisDashboardQueryHandler", "IProyectosQueryContext"),
        ("Dashboard.ObtenerKpisDashboardQueryHandler", "ITiposDocumentoQueryContext"),
        ("Dashboard.ObtenerKpisDashboardQueryHandler", "ITrabajadoresQueryContext"),
        ("Dashboard.ObtenerKpisDashboardQueryHandler", "IVisitasQueryContext"),
        ("Dashboard.ObtenerPendientePorPlataformaQueryHandler", "ICentrosQueryContext"),
        ("Dashboard.ObtenerPendientePorPlataformaQueryHandler", "IDocumentosQueryContext"),
        ("Dashboard.ObtenerPendientePorPlataformaQueryHandler", "IProveedoresPlataformaCaeQueryContext"),
        ("Dashboard.ObtenerPreferenciaDashboardQueryHandler", "IPreferenciaDashboardUsuarioRepository"),
        // Próximo vencimiento del cierre de Inicio: las tres lecturas que ya hacía el desglose para ese mismo dato.
        // La periodicidad de un Centro de Trabajo visible puede adelantar el próximo vencimiento (VencimientosEnCentros).
        ("Dashboard.ObtenerProximoVencimientoQueryHandler", "IAsignacionesQueryContext"),
        ("Dashboard.ObtenerProximoVencimientoQueryHandler", "ICentrosQueryContext"),
        ("Dashboard.ObtenerProximoVencimientoQueryHandler", "IDocumentosQueryContext"),
        ("Dashboard.ObtenerProximoVencimientoQueryHandler", "ITiposDocumentoQueryContext"),
        ("Dashboard.ObtenerProximoVencimientoQueryHandler", "ITrabajadoresQueryContext"),
        ("Dashboard.ObtenerPulsoEquipoQueryHandler", "IDocumentosQueryContext"),
        // Dividir PDF lee el catálogo de la Empresa gestionada para reconocer tipo y titular; no escribe en esas features.
        ("HerramientasPdf.ObtenerCatalogoDivisionPdfQueryHandler", "IEmpresasQueryContext"),
        ("HerramientasPdf.ObtenerCatalogoDivisionPdfQueryHandler", "ITiposDocumentoQueryContext"),
        ("HerramientasPdf.ObtenerCatalogoDivisionPdfQueryHandler", "ITrabajadoresQueryContext"),
        ("HerramientasPdf.ObtenerCatalogoDivisionPdfQueryHandler", "IVehiculosQueryContext"),
        // «Descargar» de Dividir lee la Empresa gestionada con la misma comprobación que el catálogo (existe en el Tenant y
        // es propia) antes de abrir el PDF; solo lee.
        ("HerramientasPdf.ExtraerTramoPdfQueryHandler", "IEmpresasQueryContext"),
        // Unir PDF lista y lee los Documentos de la Empresa gestionada (el universo del paquete de Empresa 360) bajo el alcance de
        // cartera; solo lee, y lo que sale de la Empresa deja el registro de acceso de siempre.
        ("HerramientasPdf.ListarDocumentosParaUnirQueryHandler", "IDocumentosQueryContext"),
        ("HerramientasPdf.ListarDocumentosParaUnirQueryHandler", "IEmpresasQueryContext"),
        ("HerramientasPdf.ListarDocumentosParaUnirQueryHandler", "IProyectosQueryContext"),
        ("HerramientasPdf.ListarDocumentosParaUnirQueryHandler", "ITiposDocumentoQueryContext"),
        ("HerramientasPdf.ListarDocumentosParaUnirQueryHandler", "ITrabajadoresQueryContext"),
        ("HerramientasPdf.UnirPdfQueryHandler", "IDocumentosQueryContext"),
        ("HerramientasPdf.UnirPdfQueryHandler", "IEmpresasQueryContext"),
        ("HerramientasPdf.UnirPdfQueryHandler", "IProyectosQueryContext"),
        ("HerramientasPdf.UnirPdfQueryHandler", "ITrabajadoresQueryContext"),
        ("Documentos.AplicarDeteccionIaDocumentoCommandHandler", "IAuditoriaExtraccionIaRepository"),
        ("Documentos.AplicarDeteccionIaDocumentoCommandHandler", "ITiposDocumentoQueryContext"),
        ("Documentos.ConfirmarVigenciaAcreditacionCommandHandler", "IProyectosQueryContext"),
        ("Documentos.CorregirRevisionIaDocumentoCommandHandler", "IAuditoriaExtraccionIaRepository"),
        ("Documentos.CorregirRevisionIaDocumentoCommandHandler", "ITiposDocumentoQueryContext"),
        ("Documentos.ObtenerRevisionesIaPendientesQueryHandler", "IDocumentosIaQueryContext"),
        ("Documentos.CrearDocumentoCommandHandler", "IClientesQueryContext"),
        ("Documentos.CrearDocumentoCommandHandler", "IEmpresasQueryContext"),
        ("Documentos.CrearDocumentoCommandHandler", "IProyectosQueryContext"),
        ("Documentos.CrearDocumentoCommandHandler", "ITiposDocumentoQueryContext"),
        ("Documentos.CrearDocumentoCommandHandler", "ITrabajadoresQueryContext"),
        ("Documentos.CrearDocumentoCommandHandler", "ITrabajoAnalisisDocumentoRepository"),
        ("Documentos.CrearDocumentoCommandHandler", "IVehiculosQueryContext"),
        ("Documentos.DetectarCamposDocumentoQueryHandler", "ITiposDocumentoQueryContext"),
        ("Documentos.DetectarCamposDocumentoQueryHandler", "ITrabajadoresQueryContext"),
        ("Documentos.EliminarDocumentoCommandHandler", "IProyectosQueryContext"),
        ("Documentos.EliminarDocumentosCommandHandler", "IProyectosQueryContext"),
        // Asignación de Cartera al restaurar: DocumentoVisibleAsync resuelve el Cliente empresarial
        // de un Documento de Proyecto, igual que al eliminarlo.
        ("Documentos.RestaurarDocumentoCommandHandler", "IProyectosQueryContext"),
        ("Documentos.MarcarAcreditacionAceptadaCommandHandler", "IProyectosQueryContext"),
        ("Documentos.MarcarAcreditacionPendienteDeSubirCommandHandler", "IProyectosQueryContext"),
        ("Documentos.MarcarAcreditacionRechazadaCommandHandler", "IProyectosQueryContext"),
        ("Documentos.RestaurarAnotacionAcreditacionCommandHandler", "IProyectosQueryContext"),
        // Centro 360, cambiar a mano el estado en la plataforma (bloque 3 del 21-10): los dos comandos comprueban que la
        // acreditación es de un canal del Centro (ICentrosQueryContext) y que su Documento se ve en la cartera
        // (IProyectosQueryContext, como el resto de comandos de acreditación). El Historial del Centro pinta, en una lectura
        // por lote, el documento, su titular (Trabajador, Empresa o Vehículo) y la plataforma de cada cambio.
        ("Documentos.CambiarEstadoAcreditacionEnCentroCommandHandler", "ICentrosQueryContext"),
        ("Documentos.CambiarEstadoAcreditacionEnCentroCommandHandler", "IProyectosQueryContext"),
        ("Documentos.DeshacerCambioEstadoAcreditacionCommandHandler", "ICentrosQueryContext"),
        ("Documentos.DeshacerCambioEstadoAcreditacionCommandHandler", "IProyectosQueryContext"),
        // El resto de comandos de acreditación (AcreditacionSubible.CargarVisibleAsync) resuelven el Centro del canal
        // (ICentrosQueryContext) para exigir que esté en la Asignación de Cartera de quien anota (ASVS V4.2.1).
        ("Documentos.MarcarAcreditacionSubidaCommandHandler", "ICentrosQueryContext"),
        ("Documentos.MarcarAcreditacionNoRequeridaCommandHandler", "ICentrosQueryContext"),
        ("Documentos.MarcarAcreditacionAceptadaCommandHandler", "ICentrosQueryContext"),
        ("Documentos.MarcarAcreditacionRechazadaCommandHandler", "ICentrosQueryContext"),
        ("Documentos.MarcarAcreditacionPendienteDeSubirCommandHandler", "ICentrosQueryContext"),
        ("Documentos.ConfirmarVigenciaAcreditacionCommandHandler", "ICentrosQueryContext"),
        ("Documentos.RestaurarAnotacionAcreditacionCommandHandler", "ICentrosQueryContext"),
        ("Documentos.DeshacerSubidaDesdeExtensionCommandHandler", "ICentrosQueryContext"),
        ("Centros.ObtenerCambiosEstadoPlataformaDeCentroQueryHandler", "IDocumentosQueryContext"),
        ("Centros.ObtenerCambiosEstadoPlataformaDeCentroQueryHandler", "ITiposDocumentoQueryContext"),
        ("Centros.ObtenerCambiosEstadoPlataformaDeCentroQueryHandler", "ITrabajadoresQueryContext"),
        ("Centros.ObtenerCambiosEstadoPlataformaDeCentroQueryHandler", "IEmpresasQueryContext"),
        ("Centros.ObtenerCambiosEstadoPlataformaDeCentroQueryHandler", "IVehiculosQueryContext"),
        ("Centros.ObtenerCambiosEstadoPlataformaDeCentroQueryHandler", "IProveedoresPlataformaCaeQueryContext"),
        // MVP2 § 14.5 (kill switch remoto, ver Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md en
        // el repositorio de negocio): «Lo he enviado» de la extensión necesita resolver
        // el proveedor del canal de la acreditación (ICentrosQueryContext) y
        // comprobar su Activo (IProveedoresPlataformaCaeQueryContext). «Marcar
        // subido» del drill-down interno no exige esta comprobación: no depende
        // del proveedor, y del canal solo para la guarda de Centro de arriba.
        ("Documentos.ConfirmarSubidaDesdeExtensionCommandHandler", "ICentrosQueryContext"),
        ("Documentos.ConfirmarSubidaDesdeExtensionCommandHandler", "IProveedoresPlataformaCaeQueryContext"),
        ("Documentos.ConfirmarSubidaDesdeExtensionCommandHandler", "IProyectosQueryContext"),
        ("Documentos.DeshacerSubidaDesdeExtensionCommandHandler", "IProyectosQueryContext"),
        ("Documentos.MarcarAcreditacionSubidaCommandHandler", "IProyectosQueryContext"),
        ("Documentos.MarcarAcreditacionNoRequeridaCommandHandler", "IProyectosQueryContext"),
        // La puerta de lectura por Id (DocumentoLegibleAsync) resuelve el Cliente empresarial de un Documento de Proyecto.
        ("Documentos.ObtenerFirmasEnCampoDocumentoQueryHandler", "IProyectosQueryContext"),
        ("Documentos.ObtenerValidacionOficialDocumentoQueryHandler", "IProyectosQueryContext"),
        // La entrega del archivo a la extensión hace las mismas preguntas que «Lo he enviado» y que la lista.
        ("Documentos.PrepararEntregaArchivoExtensionQueryHandler", "ICentrosQueryContext"),
        ("Documentos.PrepararEntregaArchivoExtensionQueryHandler", "IProveedoresPlataformaCaeQueryContext"),
        ("Documentos.PrepararEntregaArchivoExtensionQueryHandler", "IProyectosQueryContext"),
        ("Documentos.ObtenerAcreditacionesPorProveedorQueryHandler", "ICentrosQueryContext"),
        ("Documentos.ObtenerAcreditacionesPorProveedorQueryHandler", "IClientesQueryContext"),
        ("Documentos.ObtenerAcreditacionesPorProveedorQueryHandler", "IEmpresasQueryContext"),
        ("Documentos.ObtenerAcreditacionesPorProveedorQueryHandler", "IProveedoresPlataformaCaeQueryContext"),
        ("Documentos.ObtenerAcreditacionesPorProveedorQueryHandler", "ITiposDocumentoQueryContext"),
        ("Documentos.ObtenerAcreditacionesPorProveedorQueryHandler", "ITrabajadoresQueryContext"),
        ("Documentos.ObtenerPlataformasEnUsoQueryHandler", "ICentrosQueryContext"),
        ("Documentos.ObtenerPlataformasEnUsoQueryHandler", "IProveedoresPlataformaCaeQueryContext"),
        ("Documentos.ObtenerDocumentacionBaseTrabajadoresQueryHandler", "IConfiguracionQueryContext"),
        ("Documentos.ObtenerDocumentacionBaseTrabajadoresQueryHandler", "ITiposDocumentoQueryContext"),
        // D-23: sección «Plataformas CAE» de la vista rápida; lee canal y Centro, Plataforma CAE y nombre del Cliente empresarial,
        // y Proyectos y Configuración para la legibilidad y el estado documental, como ObtenerDocumentosQueryHandler.
        ("Documentos.ObtenerAcreditacionesDelDocumentoQueryHandler", "ICentrosQueryContext"),
        ("Documentos.ObtenerAcreditacionesDelDocumentoQueryHandler", "IConfiguracionQueryContext"),
        ("Documentos.ObtenerAcreditacionesDelDocumentoQueryHandler", "IEmpresasQueryContext"),
        ("Documentos.ObtenerAcreditacionesDelDocumentoQueryHandler", "IProveedoresPlataformaCaeQueryContext"),
        ("Documentos.ObtenerAcreditacionesDelDocumentoQueryHandler", "IProyectosQueryContext"),
        ("Documentos.ObtenerDocumentoPorIdQueryHandler", "IClientesQueryContext"),
        ("Documentos.ObtenerDocumentoPorIdQueryHandler", "IEmpresasQueryContext"),
        ("Documentos.ObtenerDocumentoPorIdQueryHandler", "IProyectosQueryContext"),
        ("Documentos.ObtenerDocumentoPorIdQueryHandler", "ITiposDocumentoQueryContext"),
        ("Documentos.ObtenerDocumentoPorIdQueryHandler", "ITrabajadoresQueryContext"),
        ("Documentos.ObtenerDocumentoPorIdQueryHandler", "IVehiculosQueryContext"),
        ("Documentos.ObtenerFichaDocumento360QueryHandler", "IAsignacionesQueryContext"),
        ("Documentos.ObtenerFichaDocumento360QueryHandler", "ICentrosQueryContext"),
        ("Documentos.ObtenerFichaDocumento360QueryHandler", "IConfiguracionQueryContext"),
        ("Documentos.ObtenerFichaDocumento360QueryHandler", "IEmpresasQueryContext"),
        ("Documentos.ObtenerFichaDocumento360QueryHandler", "IProveedoresPlataformaCaeQueryContext"),
        ("Documentos.ObtenerFichaDocumento360QueryHandler", "ITiposDocumentoQueryContext"),
        ("Documentos.ObtenerFichaDocumento360QueryHandler", "ITrabajadoresQueryContext"),
        ("Documentos.ObtenerDocumentosQueryHandler", "ICentrosQueryContext"),
        ("Documentos.ObtenerDocumentosQueryHandler", "IClientesQueryContext"),
        ("Documentos.ObtenerDocumentosQueryHandler", "IConfiguracionQueryContext"),
        ("Documentos.ObtenerDocumentosQueryHandler", "IEmpresasQueryContext"),
        ("Documentos.ObtenerDocumentosQueryHandler", "IProveedoresPlataformaCaeQueryContext"),
        ("Documentos.ObtenerDocumentosQueryHandler", "IProyectosQueryContext"),
        ("Documentos.ObtenerDocumentosQueryHandler", "ITiposDocumentoQueryContext"),
        ("Documentos.ObtenerDocumentosQueryHandler", "ITrabajadoresQueryContext"),
        ("Documentos.ObtenerDocumentosQueryHandler", "IVehiculosQueryContext"),
        ("Documentos.ObtenerRevisionesIaPendientesQueryHandler", "IEmpresasQueryContext"),
        ("Documentos.ObtenerRevisionesIaPendientesQueryHandler", "ITiposDocumentoQueryContext"),
        ("Documentos.ObtenerRevisionesIaPendientesQueryHandler", "ITrabajadoresQueryContext"),
        ("Documentos.RenovarDocumentoCommandHandler", "IProyectosQueryContext"),
        ("Documentos.RenovarDocumentoCommandHandler", "ITiposDocumentoQueryContext"),
        ("Documentos.RenovarDocumentoCommandHandler", "ITrabajoAnalisisDocumentoRepository"),
        // Vuelve a encolar el análisis y comprueba lo mismo que el análisis antes de leer (CondicionesDeteccionTrabajadores).
        ("Documentos.VolverAAnalizarListadoCommandHandler", "IEmpresasQueryContext"),
        ("Documentos.VolverAAnalizarListadoCommandHandler", "ITiposDocumentoQueryContext"),
        ("Documentos.VolverAAnalizarListadoCommandHandler", "ITrabajadoresQueryContext"),
        ("Documentos.VolverAAnalizarListadoCommandHandler", "ITrabajoAnalisisDocumentoRepository"),
        // Mismo par que RenovarDocumentoCommandHandler: DocumentoAlcanceExtensions.DocumentoVisibleAsync
        // necesita IProyectosQueryContext para resolver el ClienteId de un Documento de Proyecto,
        // y la guarda de perfil oficial (Fase A de firma en campo) necesita ITiposDocumentoQueryContext.
        ("Documentos.FirmarDocumentoEnCampoCommandHandler", "IProyectosQueryContext"),
        ("Documentos.FirmarDocumentoEnCampoCommandHandler", "ITiposDocumentoQueryContext"),
        // El sello guardado (Fase A de firma en campo) cuelga de la Empresa —
        // necesita confirmar que existe antes de guardarle un sello.
        ("Documentos.GuardarSelloEmpresaCommandHandler", "IEmpresaRepository"),
        // El selector de "incluir sello" en la pestaña Firma necesita el
        // nombre de las Empresas del tenant que tienen sello guardado.
        ("Documentos.ObtenerEmpresasConSelloGuardadoQueryHandler", "IEmpresasQueryContext"),
        ("Documentos.ResolverRevisionIaDocumentoCommandHandler", "IAuditoriaExtraccionIaRepository"),
        ("Empresas.CrearEmpresaCommandHandler", "IClientesQueryContext"),
        ("Empresas.EditarEmpresaCommandHandler", "IClientesQueryContext"),
        // F4.2c — RelacionEmpresarial es la única fuente de escritura de los
        // vínculos empresariales (R6 aceptada 2026-08-27): estos cruces de
        // feature son el destino final del diseño, no una transición.
        ("Empresas.CrearEmpresaCommandHandler", "IRelacionEmpresarialRepository"),
        ("Empresas.EditarEmpresaCommandHandler", "IRelacionEmpresarialRepository"),
        // D3 (2026-11-19, DN-7): restaurar una Empresa con Clientes empresariales vigentes se cierra al Tenant TEC sin línea
        // Outbound; solo lee si tiene alguno.
        ("Empresas.RestaurarEmpresaCommandHandler", "IRelacionEmpresarialRepository"),
        ("Empresas.ObtenerCentrosConActividadDeEmpresaQueryHandler", "IAsignacionesQueryContext"),
        ("Empresas.ObtenerCentrosConActividadDeEmpresaQueryHandler", "ICentrosQueryContext"),
        ("Empresas.ObtenerCentrosConActividadDeEmpresaQueryHandler", "IClientesQueryContext"),
        // Los Centros en los que la Empresa figura como contratista, para enseñarlos antes de darla de baja.
        ("Empresas.ObtenerEfectoBajaEmpresasQueryHandler", "ICentrosQueryContext"),
        ("Empresas.ObtenerVigenciaEmpresaQueryHandler", "IAsignacionesQueryContext"),
        ("Empresas.ObtenerVigenciaEmpresaQueryHandler", "ICentrosQueryContext"),
        ("Empresas.ObtenerVigenciaEmpresaQueryHandler", "IConfiguracionQueryContext"),
        ("Empresas.ObtenerVigenciaEmpresaQueryHandler", "IDocumentosQueryContext"),
        ("Empresas.ObtenerVigenciaEmpresaQueryHandler", "ITiposDocumentoQueryContext"),
        ("Empresas.ObtenerVigenciaEmpresaQueryHandler", "ITrabajadoresQueryContext"),
        ("Empresas.ObtenerCentrosConActividadDeEmpresaQueryHandler", "ITrabajadoresQueryContext"),
        ("Empresas.ObtenerClientesDeEmpresaQueryHandler", "IClientesQueryContext"),
        ("Empresas.ObtenerCumplimientoEmpresaQueryHandler", "IAsignacionesQueryContext"),
        ("Empresas.ObtenerCumplimientoEmpresaQueryHandler", "ITrabajadoresQueryContext"),
        ("Empresas.ObtenerEmpresasQueryHandler", "IAsignacionesQueryContext"),
        // Módulo 8 § 4.1 (2026-09-17): filtrar/ordenar por EstadoDocumental
        // pasa de materializar todas las Empresas visibles a una subconsulta
        // correlacionada (MIN por propietario) contra Documentos, con los
        // umbrales de ParametroSistema — mismo patrón que ObtenerDocumentosQuery.
        ("Empresas.ObtenerEmpresasQueryHandler", "IConfiguracionQueryContext"),
        ("Empresas.ObtenerEmpresasQueryHandler", "IDocumentosQueryContext"),
        ("Empresas.ObtenerEmpresasQueryHandler", "ITrabajadoresQueryContext"),
        ("Facturacion.CrearTarifaClienteCommandHandler", "IClientesQueryContext"),
        ("Facturacion.ObtenerResumenFacturacionQueryHandler", "IAsignacionesQueryContext"),
        ("Facturacion.ObtenerResumenFacturacionQueryHandler", "ICentrosQueryContext"),
        ("Facturacion.ObtenerResumenFacturacionQueryHandler", "IClientesQueryContext"),
        ("Facturacion.ObtenerResumenFacturacionQueryHandler", "IDocumentosQueryContext"),
        ("Facturacion.ObtenerResumenFacturacionQueryHandler", "IProyectosQueryContext"),
        ("Facturacion.ObtenerResumenFacturacionQueryHandler", "ITrabajadoresQueryContext"),
        ("Facturacion.ObtenerResumenFacturacionQueryHandler", "IVisitasQueryContext"),
        ("Facturacion.ObtenerTarifasClienteQueryHandler", "IClientesQueryContext"),
        ("Gestiones.CrearGestionesParaTrabajadorCommandHandler", "IAsignacionesQueryContext"),
        // Asignación de Cartera: el ítem sugerido y el mensaje de origen solo se enlazan si la Conversación es visible.
        ("Gestiones.CrearGestionesParaTrabajadorCommandHandler", "IComunicacionesQueryContext"),
        // La versión de esa Conversación se compara al guardar: reasignada entre medias, no se guarda nada.
        ("Gestiones.CrearGestionesParaTrabajadorCommandHandler", "IConversacionRepository"),
        ("Gestiones.CrearGestionesParaTrabajadorCommandHandler", "IDetalleSugerenciaGestionCorreoRepository"),
        ("Gestiones.CrearGestionesParaTrabajadorCommandHandler", "ITipoDocumentoRepository"),
        ("Gestiones.ObtenerGestionesQueryHandler", "ICentrosQueryContext"),
        ("Gestiones.ObtenerGestionesQueryHandler", "ITiposDocumentoQueryContext"),
        ("Gestiones.ObtenerGestionesQueryHandler", "ITrabajadoresQueryContext"),
        // Gestión automática (especificación de Gestión de varios pasos, § 4.1): agrupa las acreditaciones en
        // plataforma de un Documento, así que sus consultas leen Documentos y accesos de Centro y resuelven además la
        // cabecera (Tipo, titular, Empresa gestionada) y el nombre de la plataforma.
        // «Datos a mano» › Centro: el inicio de la Asignación del Trabajador titular a cada Centro de los pasos.
        ("Gestiones.ObtenerGestionAutomaticaQueryHandler", "IAsignacionesQueryContext"),
        ("Gestiones.ObtenerGestionAutomaticaQueryHandler", "ICentrosQueryContext"),
        ("Gestiones.ObtenerGestionAutomaticaQueryHandler", "IDocumentosQueryContext"),
        ("Gestiones.ObtenerGestionAutomaticaQueryHandler", "IEmpresasQueryContext"),
        ("Gestiones.ObtenerGestionAutomaticaQueryHandler", "IProveedoresPlataformaCaeQueryContext"),
        ("Gestiones.ObtenerGestionAutomaticaQueryHandler", "ITiposDocumentoQueryContext"),
        ("Gestiones.ObtenerGestionAutomaticaQueryHandler", "ITrabajadoresQueryContext"),
        ("Gestiones.ObtenerGestionesAutomaticasQueryHandler", "ICentrosQueryContext"),
        ("Gestiones.ObtenerGestionesAutomaticasQueryHandler", "IDocumentosQueryContext"),
        ("Gestiones.ObtenerGestionesAutomaticasQueryHandler", "IEmpresasQueryContext"),
        ("Gestiones.ObtenerGestionesAutomaticasQueryHandler", "IProveedoresPlataformaCaeQueryContext"),
        ("Gestiones.ObtenerGestionesAutomaticasQueryHandler", "ITiposDocumentoQueryContext"),
        ("Gestiones.ObtenerGestionesAutomaticasQueryHandler", "ITrabajadoresQueryContext"),
        ("Importacion.EjecutarImportacionCombinadaCommandHandler", "ICentroRepository"),
        ("Importacion.EjecutarImportacionCombinadaCommandHandler", "ICentrosQueryContext"),
        ("Importacion.EjecutarImportacionCombinadaCommandHandler", "IEmpresaRepository"),
        ("Importacion.EjecutarImportacionCombinadaCommandHandler", "IEmpresasQueryContext"),
        ("Importacion.EjecutarImportacionCombinadaCommandHandler", "ITrabajadoresQueryContext"),
        ("Importacion.EjecutarImportacionCombinadaCommandHandler", "ITrabajadorRepository"),
        // F4.2c — mismo destino final que el bloque de Empresas de arriba.
        ("Importacion.EjecutarImportacionCombinadaCommandHandler", "IRelacionEmpresarialRepository"),
        // Plantilla maestra del Importador (Paso 1): mismo destino y justificación que el bloque de la Combinada de arriba.
        ("Importacion.EjecutarImportacionMaestraCommandHandler", "ICentroRepository"),
        ("Importacion.EjecutarImportacionMaestraCommandHandler", "ICentrosQueryContext"),
        ("Importacion.EjecutarImportacionMaestraCommandHandler", "IEmpresaRepository"),
        ("Importacion.EjecutarImportacionMaestraCommandHandler", "IEmpresasQueryContext"),
        ("Importacion.EjecutarImportacionMaestraCommandHandler", "IRelacionEmpresarialRepository"),
        ("Importacion.EjecutarImportacionMaestraCommandHandler", "ITrabajadorRepository"),
        ("Importacion.EjecutarImportacionCommandHandler", "IAsignacionesQueryContext"),
        ("Importacion.EjecutarImportacionCommandHandler", "IAsignacionRepository"),
        ("Importacion.EjecutarImportacionCommandHandler", "ICentrosQueryContext"),
        ("Importacion.EjecutarImportacionCommandHandler", "IClientesQueryContext"),
        ("Importacion.EjecutarImportacionCommandHandler", "IDocumentoRepository"),
        ("Importacion.EjecutarImportacionCommandHandler", "IDocumentosQueryContext"),
        ("Importacion.EjecutarImportacionCommandHandler", "IEmpresaRepository"),
        ("Importacion.EjecutarImportacionCommandHandler", "IEmpresasQueryContext"),
        ("Importacion.EjecutarImportacionCommandHandler", "ITiposDocumentoQueryContext"),
        ("Importacion.EjecutarImportacionCommandHandler", "ITrabajadoresQueryContext"),
        ("Importacion.EjecutarImportacionCommandHandler", "ITrabajadorRepository"),
        ("Incidencias.CrearIncidenciaCommandHandler", "ICentrosQueryContext"),
        ("Incidencias.CrearIncidenciaCommandHandler", "ITrabajadoresQueryContext"),
        ("Incidencias.EditarIncidenciaCommandHandler", "ITrabajadoresQueryContext"),
        ("Incidencias.ObtenerIncidenciaPorIdQueryHandler", "ICentrosQueryContext"),
        ("Incidencias.ObtenerIncidenciasQueryHandler", "ICentrosQueryContext"),
        ("Incidencias.ObtenerIncidenciasQueryHandler", "ITrabajadoresQueryContext"),
        ("Integraciones.ConectarBuzonMicrosoft365CommandHandler", "IEmpresaRepository"),
        ("Integraciones.CrearLineaWhatsAppCommandHandler", "IEmpresaRepository"),
        ("Integraciones.ObtenerConexionesIntegracionQueryHandler", "IClientesQueryContext"),
        ("Integraciones.ObtenerLineasWhatsAppQueryHandler", "IClientesQueryContext"),
        // Alta de plantilla exige un TipoDocumento existente cuyo Ambito coincida
        // (mismo criterio que Documentos.CrearDocumentoCommandHandler).
        ("Plantillas.CrearPlantillaDocumentoCommandHandler", "ITiposDocumentoQueryContext"),
        // Generación individual: resuelve TipoDocumento/Empresa/Trabajador/Centro/
        // Cliente/ContactoAgenda para rellenar la plantilla y crea el Documento real
        // (Domain.Documentos.IDocumentoRepository, otra feature de Domain).
        ("Plantillas.GenerarDocumentoIndividualCommandHandler", "IAsignacionRepository"),
        ("Plantillas.GenerarDocumentoIndividualCommandHandler", "ICentrosQueryContext"),
        ("Plantillas.GenerarDocumentoIndividualCommandHandler", "IClientesQueryContext"),
        ("Plantillas.GenerarDocumentoIndividualCommandHandler", "IContactosAgendaQueryContext"),
        ("Plantillas.GenerarDocumentoIndividualCommandHandler", "IDocumentoRepository"),
        ("Plantillas.GenerarDocumentoIndividualCommandHandler", "IEmpresasQueryContext"),
        ("Plantillas.GenerarDocumentoIndividualCommandHandler", "ITiposDocumentoQueryContext"),
        ("Plantillas.GenerarDocumentoIndividualCommandHandler", "ITrabajadoresQueryContext"),
        // Progreso de lote: nombre del trabajador de cada item, para no obligar a la UI a resolverlo aparte.
        ("Plantillas.ObtenerLoteGeneracionDocumentosQueryHandler", "ITrabajadoresQueryContext"),
        // Trazabilidad: nombre del trabajador/empresa de cada DocumentoGenerado.
        ("Plantillas.ObtenerDocumentosGeneradosQueryHandler", "ITrabajadoresQueryContext"),
        ("Plantillas.ObtenerDocumentosGeneradosQueryHandler", "IEmpresasQueryContext"),
        // Asignación de Cartera de cada DocumentoGenerado (AlcanceDeDocumentosGenerados): verlo exige poder leer el
        // Documento del que cuelga (DocumentosLegiblesAsync, que resuelve el Cliente empresarial de un Proyecto).
        ("Plantillas.ObtenerDocumentosGeneradosQueryHandler", "IDocumentosQueryContext"),
        ("Plantillas.ObtenerDocumentosGeneradosQueryHandler", "IProyectosQueryContext"),
        ("Plantillas.ObtenerTotalDocumentosGeneradosConAvisosQueryHandler", "IDocumentosQueryContext"),
        ("Plantillas.ObtenerTotalDocumentosGeneradosConAvisosQueryHandler", "IProyectosQueryContext"),
        // Lote de generación (progreso y procesado de un ítem), todo o nada: el documento generado de cada ítem pasa la
        // misma puerta que la lista de trazabilidad (AlcanceDeLotesGeneracion.LoteVisibleEnteroAsync).
        ("Plantillas.ObtenerLoteGeneracionDocumentosQueryHandler", "IDocumentosQueryContext"),
        ("Plantillas.ObtenerLoteGeneracionDocumentosQueryHandler", "IProyectosQueryContext"),
        ("Plantillas.ObtenerLotesEnCursoDeVersionQueryHandler", "IDocumentosQueryContext"),
        ("Plantillas.ObtenerLotesEnCursoDeVersionQueryHandler", "IProyectosQueryContext"),
        ("Plantillas.ProcesarItemLoteGeneracionCommandHandler", "IDocumentosQueryContext"),
        ("Plantillas.ProcesarItemLoteGeneracionCommandHandler", "IProyectosQueryContext"),
        // Soporte TALVEG universal (ADR-011 § 8.9): una concesión global de
        // SoporteLectura cubre cualquier Guid, así que la apertura comprueba que
        // el Tenant objetivo existe. Solo lee Tenants, nunca contenido del Tenant.
        ("Plataforma.AbrirSesionPrivilegiadaCommandHandler", "ITenantsQueryContext"),
        // Segundo factor configurable por TALVEG (decisión del 2026-11-08): el comando rechaza un Tenant
        // de plataforma como objetivo y la pantalla lee el valor vigente de la exigencia, como
        // AutoridadSeguridadAcceso y ObtenerSeguridadAccesoQuery. La escritura es de la función de la base.
        ("Plataforma.CambiarSegundoFactorDelTenantPorPlataformaCommandHandler", "ITenantsQueryContext"),
        ("Plataforma.ObtenerAjusteSegundoFactorPorPlataformaQueryHandler", "IConfiguracionQueryContext"),
        ("Proyectos.AsignarTecnicoProyectoCommandHandler","ITrabajadoresQueryContext"),
        ("Proyectos.CrearProyectoCommandHandler", "ICentrosQueryContext"),
        // Alta de un contrato de acceso (Inbound M1): como CrearProyecto, comprueba que el Centro es del Cliente y que la
        // Empresa contratista, solo por su Id, está en el universo del selector (AlcanceEmpresasContratistas, B-06), lo que
        // lee también las Relaciones Empresariales para saber si tiene rol.
        ("ContratosAcceso.CrearContratoAccesoCommandHandler", "ICentrosQueryContext"),
        ("ContratosAcceso.CrearContratoAccesoCommandHandler", "IEmpresasQueryContext"),
        // El alta y la ficha Inbound proyectan Centros activos y los nombres de sus titulares en el Tenant propietario.
        ("ContratosAcceso.ObtenerCentrosParaAltaContratoAccesoQueryHandler", "ICentrosQueryContext"),
        ("ContratosAcceso.ObtenerCentrosParaAltaContratoAccesoQueryHandler", "IEmpresasQueryContext"),
        ("ContratosAcceso.ObtenerCentroInboundPorIdQueryHandler", "ICentrosQueryContext"),
        ("ContratosAcceso.ObtenerCentroInboundPorIdQueryHandler", "IEmpresasQueryContext"),
        // El alta y la lista de los Centros propios del Tenant TCE (issue 748) resuelven en el servidor su Empresa propia.
        ("CentrosPropios.CrearCentroPropioCommandHandler", "IEmpresasQueryContext"),
        ("CentrosPropios.CrearCentroPropioCommandHandler", "ICentroRepository"),
        ("CentrosPropios.ObtenerCentrosPropiosQueryHandler", "IEmpresasQueryContext"),
        ("CentrosPropios.ObtenerCentrosPropiosQueryHandler", "ICentrosQueryContext"),
        // Plantillas y portería leen los Centros ya gestionables y las Empresas de la cartera
        // para identificar y rotular los Clientes empresariales admitidos como referencia de plantilla.
        ("InformacionCentro.ObtenerCentrosParaGestionInboundQueryHandler", "ICentrosQueryContext"),
        ("InformacionCentro.ObtenerCentrosParaGestionInboundQueryHandler", "IEmpresasQueryContext"),
        // El alta de una participación comprueba la elegibilidad de la Empresa contratista igual que el alta del contrato.
        ("ContratosAcceso.AnadirParticipacionContratoAccesoCommandHandler", "IEmpresasQueryContext"),
        // Selector y alta mínima de la Empresa contratista del paso 1 del alta de un contrato de acceso (B-06): lee las Empresas
        // contraparte del Tenant actual y crea (o reutiliza por CIF) una Empresa contraparte sin rol en la Empresa del Núcleo,
        // sin pasar por Outbound (ADR-013 § 4.3). Solo el Tenant propietario actual, con filtro de Tenant y RLS debajo. Las
        // Relaciones Empresariales solo se leen para saber si una Empresa contraparte tiene rol (AlcanceEmpresasContratistas).
        ("ContratosAcceso.ObtenerEmpresasContratistasQueryHandler", "IEmpresasQueryContext"),
        // Listado de Empresas contratistas del Cliente empresarial: las mismas Empresas contraparte libres que el selector, sin la
        // excepción de lectura de ese selector. Solo lectura y solo desde el lado de gestión.
        ("ContratosAcceso.ObtenerListadoEmpresasContratistasQueryHandler", "IEmpresasQueryContext"),
        ("ContratosAcceso.DarDeAltaEmpresaContratistaCommandHandler", "IEmpresaRepository"),
        ("ContratosAcceso.DarDeAltaEmpresaContratistaCommandHandler", "IEmpresasQueryContext"),
        // Control de acceso (Inbound AF-01): el Centro asignado se comprueba o se nombra, solo por su Id y su nombre.
        ("ControlAcceso.AsignarCentrosControlAccesoCommandHandler", "ICentrosQueryContext"),
        ("ControlAcceso.ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler", "ICentrosQueryContext"),
        ("ControlAcceso.ObtenerMisCentrosDeControlAccesoQueryHandler", "ICentrosQueryContext"),
        // «Quién lee mis documentos» (B-09b): cuenta solo los Trabajadores asignados que no están eliminados ni
        // anonimizados (C4), por su Id. Solo lectura, del propio Tenant TEC.
        ("ConsentimientoLectura.ObtenerQuienLeeQueryHandler", "ITrabajadoresQueryContext"),
        // Asignar un Trabajador a un contrato de acceso (B-09b, PR 2, C4): comprueba que el Trabajador es del propio Tenant
        // TEC y no está eliminado ni anonimizado, solo por su Id. No escribe en Trabajadores.
        ("ConsentimientoLectura.AsignarTrabajadorContratoAccesoCommandHandler", "ITrabajadoresQueryContext"),
        // Partida 1 de Inbound: la asignación en lote (lo mismo para varios Ids) y el detalle del contrato del Tenant TEC, que
        // lista sus Trabajadores vivos para elegir y nombrar los asignados. Solo lectura, del propio Tenant TEC.
        ("ConsentimientoLectura.AsignarTrabajadoresContratoAccesoCommandHandler", "ITrabajadoresQueryContext"),
        ("ConsentimientoLectura.ObtenerAsignacionesContratoTecQueryHandler", "ITrabajadoresQueryContext"),
        // Ventana del primer acceso: si el propio Tenant está acreditado como Empresa contratista y activo. Decide a quién se le
        // enseña, no qué puede hacer. Solo lectura de su fila.
        ("ConsentimientoLectura.ObtenerPrimerAccesoTecQueryHandler", "ITenantsQueryContext"),
        // El bloqueo de escritura del propio Tenant, releído tras esperar el candado. Solo lectura de su fila.
        ("ConsentimientoLectura.DarConsentimientoLecturaCommandHandler", "ITenantsQueryContext"),
        ("ConsentimientoLectura.ContinuarSinAutorizarLecturaCommandHandler", "ITenantsQueryContext"),
        // Su Empresa propia única (EP-6), solo la razón social, como ObtenerRequerimientosTecQuery.
        ("ConsentimientoLectura.GestionarPropuestaSubcontratacionTecCommandHandler", "IEmpresasQueryContext"),
        ("ConsentimientoLectura.ObtenerAsignacionesContratoTecQueryHandler", "IEmpresasQueryContext"),
        // Aceptar o rechazar un contrato de acceso (B-09b, PR 2): la base no audita la transición de
        // app_inbound_tec_decidir_contrato, así que el handler escribe la fila de RegistroAuditoria (ContratoAceptado o
        // ContratoRechazado) en el Tenant TEC, dentro de la misma ITransaccionDeComando: sin fila no hay transición. Solo
        // inserta por GuardarAsync, como RegistroExportacionService; no lee ni modifica la auditoría.
        ("ConsentimientoLectura.DecidirContratoAccesoTecCommandHandler", "IRegistroAccesoDatoSensibleRepository"),
        ("ConsentimientoLectura.DecidirTenantTceCommandHandler", "IRegistroAccesoDatoSensibleRepository"),
        // Confirmar o rechazar una asignación del Tenant TEC (asignaciones confirmables, PR 2): la base no audita la
        // transición de app_inbound_tce_decidir_asignacion y la fila del Tenant TEC no guarda quién decidió (P-4), así que el
        // handler escribe la fila de RegistroAuditoria (AsignacionConfirmada o AsignacionRechazada) en el Tenant TCE, dentro
        // de la misma ITransaccionDeComando. Solo inserta por GuardarAsync; no lee ni modifica la auditoría.
        ("ContratosAcceso.DecidirAsignacionTrabajadorCommandHandler", "IRegistroAccesoDatoSensibleRepository"),
        // Requerimientos del Tenant TEC (demo Inbound, P1): cruza los requisitos de la lectura inversa X-2 con los
        // Trabajadores asignados y la Empresa propia, con los tipos del catálogo propio del mismo nombre (D1), sus documentos
        // vigentes y los umbrales de vigencia. Todo es del propio Tenant TEC; lo de otro Tenant llega solo por X-2.
        // X-7. El PDF se rellena en el Tenant TEC con su Empresa propia y los Trabajadores con asignación confirmada.
        ("FormulariosCentro.DescargarFormularioCentroTecQueryHandler", "IEmpresasQueryContext"),
        ("FormulariosCentro.DescargarFormularioCentroTecQueryHandler", "ITrabajadoresQueryContext"),
        ("AutorizacionesLectura.ObtenerPlanDocumentalTecQueryHandler", "ITrabajadoresQueryContext"),
        ("AutorizacionesLectura.ObtenerPlanDocumentalTecQueryHandler", "IConsentimientoLecturaQueryContext"),
        ("AutorizacionesLectura.ObtenerHistorialDocumentalTecQueryHandler", "ITiposDocumentoQueryContext"),
        ("AutorizacionesLectura.ObtenerHistorialDocumentalTecQueryHandler", "IDocumentosQueryContext"),
        ("AutorizacionesLectura.ObtenerRequerimientosTecQueryHandler", "ITrabajadoresQueryContext"),
        ("AutorizacionesLectura.ObtenerRequerimientosTecQueryHandler", "IEmpresasQueryContext"),
        ("AutorizacionesLectura.ObtenerRequerimientosTecQueryHandler", "ITiposDocumentoQueryContext"),
        ("AutorizacionesLectura.ObtenerRequerimientosTecQueryHandler", "IDocumentosQueryContext"),
        ("AutorizacionesLectura.ObtenerRequerimientosTecQueryHandler", "IConfiguracionQueryContext"),
        // B-09b: los Trabajadores sujetos de un requerimiento son los de la asignación sin retirar al mismo Tenant TCE,
        // contrato y Centro, Pendiente de confirmar o Confirmada (D5 y C-1; la lectura del Tenant TCE, C4, exige la Confirmada), no
        // los de la autorización M1. Solo lee las asignaciones del propio Tenant TEC; no escribe.
        ("AutorizacionesLectura.ObtenerRequerimientosTecQueryHandler", "IConsentimientoLecturaQueryContext"),
        // Carné del Trabajador del Tenant TEC (AF-04): las credenciales llegan solo por la lectura entre Tenants
        // ILectorCredencialesTec; el nombre, el puesto y la razón social de la Empresa salen del propio Trabajador y de su
        // Empresa en el Tenant TEC activo, no de la instantánea del Tenant TCE. Solo lectura, del propio Tenant.
        ("CredencialesAcceso.ObtenerCarnesTecQueryHandler", "ITrabajadoresQueryContext"),
        ("CredencialesAcceso.ObtenerCarnesTecQueryHandler", "IEmpresasQueryContext"),
        // Mis ingresos del Tenant TEC (AF-15): los ingresos llegan solo por la lectura entre Tenants ILectorIngresosTec; el
        // nombre sale del propio Trabajador del Tenant TEC activo, no de la instantánea del Tenant TCE. Solo lectura, del
        // propio Tenant.
        ("AccesoFisico.ObtenerIngresosTecQueryHandler", "ITrabajadoresQueryContext"),
        // Subida a un requerimiento (demo Inbound, P2): elige el tipo propio del mismo nombre (D1) y busca el documento
        // vigente propio del sujeto para decidir entre crear y renovar; escribe por CrearDocumento/RenovarDocumento.
        ("AutorizacionesLectura.SubirDocumentoRequerimientoTecCommandHandler", "ITiposDocumentoQueryContext"),
        ("AutorizacionesLectura.SubirDocumentoRequerimientoTecCommandHandler", "IDocumentosQueryContext"),
        // Copias de evidencia validada (Inbound M1, PR 4): la entidad vive en su propio espacio de dominio
        // (Domain.Inbound.EvidenciasInbound) y sus handlers en el de los contratos de acceso, porque la autoridad es la del
        // contrato. El registro valida el Tipo de Documento del catálogo propio y toma el sujeto de un Documento de
        // Empresa de la Empresa contratista local del contrato, solo por su Id; las consultas nombran el tipo.
        // Credencial de acceso físico (AF-02): el sujeto acreditable sale de la Asignación individual confirmada y vigente (lectura
        // acotada del contexto de contratos) y de las evidencias de los contratos de acceso que el actor ve. Solo lectura de esos
        // dos contextos; la credencial vive en su propia feature.
        ("AccesoFisico.EmitirCredencialCommandHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.EmitirCredencialCommandHandler", "IEvidenciasInboundQueryContext"),
        ("AccesoFisico.RegenerarCredencialCommandHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.RegenerarCredencialCommandHandler", "IEvidenciasInboundQueryContext"),
        ("AccesoFisico.RevocarCredencialCommandHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.RevocarCredencialCommandHandler", "IEvidenciasInboundQueryContext"),
        // Las credenciales de un contrato de acceso (pantallas del Gestor CAE): solo lectura. Los Trabajadores salen de las
        // evidencias del contrato y su acceso hoy del mismo cálculo que «Aptos hoy» (EvaluadorAptitudInbound: contratos,
        // evidencias, plantillas y tipos).
        ("AccesoFisico.ObtenerCredencialesContratoAccesoQueryHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.ObtenerCredencialesContratoAccesoQueryHandler", "IEvidenciasInboundQueryContext"),
        ("AccesoFisico.ObtenerCredencialesContratoAccesoQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("AccesoFisico.ObtenerCredencialesContratoAccesoQueryHandler", "ITiposDocumentoQueryContext"),
        // Comprobar la credencial en el Centro (AF-05b): solo lectura. El Centro asignado a la portería (ControlAcceso), el
        // mismo cálculo que «Aptos hoy» (EvaluadorAptitudInbound: contratos, evidencias, plantillas y tipos) y la razón social
        // de la Empresa contratista del contrato que la proyección cita.
        ("AccesoFisico.ComprobarCredencialQueryHandler", "IUsuarioControlAccesoCentroRepository"),
        ("AccesoFisico.ComprobarCredencialQueryHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.ComprobarCredencialQueryHandler", "IEvidenciasInboundQueryContext"),
        ("AccesoFisico.ComprobarCredencialQueryHandler", "IPendientesValidacionInboundQueryContext"),
        ("AccesoFisico.ComprobarCredencialQueryHandler", "IVeredictosInboundQueryContext"),
        ("AccesoFisico.ComprobarCredencialQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("AccesoFisico.ComprobarCredencialQueryHandler", "ITiposDocumentoQueryContext"),
        ("AccesoFisico.ComprobarCredencialQueryHandler", "IEmpresasQueryContext"),
        // Bitácora de ingresos (AF-08a): solo lectura. La Asignación de Cartera se resuelve por el Cliente empresarial del
        // contrato de acceso de la entrada, y el Centro y la Empresa contratista se nombran desde sus propios contextos.
        ("AccesoFisico.ObtenerBitacoraIngresosQueryHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.ObtenerBitacoraIngresosQueryHandler", "ICentrosQueryContext"),
        ("AccesoFisico.ObtenerBitacoraIngresosQueryHandler", "IEmpresasQueryContext"),
        // Informe de permanencia (AF-11): resume el universo de la bitácora con su misma consulta, así que lee lo mismo que ella.
        ("AccesoFisico.ObtenerInformePermanenciaQueryHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.ObtenerInformePermanenciaQueryHandler", "ICentrosQueryContext"),
        ("AccesoFisico.ObtenerInformePermanenciaQueryHandler", "IEmpresasQueryContext"),
        // B-29: la Información del Centro es de un Centro. Publicar lee el Centro para su Tenant propietario (la carpeta del PDF) y
        // su cartera; el listado del Tenant TCE nombra el Centro y espera el acuse de las Empresas contratistas con Participación
        // vigente en los contratos de acceso del Centro, con la razón social de la Empresa contraparte.
        ("InformacionCentro.PublicarInformacionCentroCommandHandler", "ICentrosQueryContext"),
        ("InformacionCentro.PublicarVersionInformacionCentroCommandHandler", "ICentrosQueryContext"),
        ("InformacionCentro.ObtenerCentrosParaPublicarInformacionQueryHandler", "ICentrosQueryContext"), // los Centros de «Añadir documento», con el criterio del Command
        ("InformacionCentro.ObtenerInformacionCentroQueryHandler", "ICentrosQueryContext"),
        ("InformacionCentro.ObtenerInformacionCentroQueryHandler", "IContratosAccesoQueryContext"),
        ("InformacionCentro.ObtenerInformacionCentroQueryHandler", "IEmpresasQueryContext"),
        // Revisión de la #435: «Esperada» exige la línea Inbound vigente del Tenant TCE, como app_inbound_tenant_contratista_del_contrato,
        // con el puerto del propio módulo Inbound (el mismo que LineaInboundVigenteQueryHandler).
        ("InformacionCentro.ObtenerInformacionCentroQueryHandler", "ILineaInboundQueryContext"),
        // Trabajadores de las Empresas contratistas: solo lectura. Los contratos dicen qué asignaciones se pueden pedir y de qué
        // Empresa contratista son; cada contrato se lee después con su propia consulta, que vuelve a autorizar.
        ("TrabajadoresContratistas.ObtenerTrabajadoresContratistasQueryHandler", "IContratosAccesoQueryContext"),
        // El alta y la corrección comprueban la cartera de cada contrato antes de llamar a la función, que vuelve a autorizar.
        ("TrabajadoresContratistas.CorregirTrabajadorContratistaCommandHandler", "IContratosAccesoQueryContext"),
        ("TrabajadoresContratistas.DarDeAltaTrabajadorContratistaCommandHandler", "IContratosAccesoQueryContext"),
        // Presentes ahora de un Centro (AF-10): solo lectura. El Centro y la Empresa contratista se nombran desde sus propios contextos;
        // la portería, ademas, lee el Centro que tiene asignado (ControlAcceso), igual que la comprobacion de la credencial.
        ("AccesoFisico.ObtenerConcurrenciaCentroQueryHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.ObtenerPlanificacionCentroQueryHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.ObtenerPreviaPermisoTrabajoQueryHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.ObtenerPreviaPermisoTrabajoQueryHandler", "IEvidenciasInboundQueryContext"),
        ("AccesoFisico.ObtenerPreviaPermisoTrabajoQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("AccesoFisico.ObtenerPreviaPermisoTrabajoQueryHandler", "ITiposDocumentoQueryContext"),
        ("AccesoFisico.ObtenerSolicitudesPermisoTrabajoQueryHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.ObtenerSolicitudesPermisoTrabajoQueryHandler", "IEvidenciasInboundQueryContext"),
        ("AccesoFisico.ObtenerSolicitudesPermisoTrabajoQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("AccesoFisico.ObtenerSolicitudesPermisoTrabajoQueryHandler", "ITiposDocumentoQueryContext"),
        ("AccesoFisico.ObtenerSucesosCentroQueryHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.ObtenerConciliacionAccesoQueryHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.ObtenerConciliacionAccesoQueryHandler", "IEvidenciasInboundQueryContext"),
        ("AccesoFisico.ObtenerConciliacionAccesoQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("AccesoFisico.ObtenerConciliacionAccesoQueryHandler", "ITiposDocumentoQueryContext"),
        ("AccesoFisico.ObtenerListaEvacuacionDelCentroQueryHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.ObtenerListaEvacuacionEnPorteriaQueryHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.ObtenerPresentesAhoraDelCentroQueryHandler", "ICentrosQueryContext"),
        ("AccesoFisico.ObtenerPresentesAhoraDelCentroQueryHandler", "IEmpresasQueryContext"),
        ("AccesoFisico.ObtenerPresentesAhoraEnPorteriaQueryHandler", "ICentrosQueryContext"),
        ("AccesoFisico.ObtenerPresentesAhoraEnPorteriaQueryHandler", "IEmpresasQueryContext"),
        ("AccesoFisico.ObtenerPresentesAhoraEnPorteriaQueryHandler", "IUsuarioControlAccesoCentroRepository"),
        // Registrar entrada y salida (AF-06b): reevalúan con el mismo ComprobadorCredencialEnCentro que la comprobación, así que
        // leen lo mismo que ella salvo la razón social. Escriben solo en su propia feature (RegistrosAcceso).
        ("AccesoFisico.RegistrarEntradaCommandHandler", "IUsuarioControlAccesoCentroRepository"),
        ("AccesoFisico.RegistrarEntradaCommandHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.RegistrarEntradaCommandHandler", "IEvidenciasInboundQueryContext"),
        ("AccesoFisico.RegistrarEntradaCommandHandler", "IPlantillasRequisitosQueryContext"),
        ("AccesoFisico.RegistrarEntradaCommandHandler", "ITiposDocumentoQueryContext"),
        ("AccesoFisico.RegistrarSalidaCommandHandler", "IUsuarioControlAccesoCentroRepository"),
        ("AccesoFisico.RegistrarSalidaCommandHandler", "IContratosAccesoQueryContext"),
        ("AccesoFisico.RegistrarSalidaCommandHandler", "IEvidenciasInboundQueryContext"),
        ("AccesoFisico.RegistrarSalidaCommandHandler", "IPlantillasRequisitosQueryContext"),
        ("AccesoFisico.RegistrarSalidaCommandHandler", "ITiposDocumentoQueryContext"),
        ("AccesoFisico.RegistrarSalidaManualCommandHandler", "IUsuarioControlAccesoCentroRepository"),
        ("ContratosAcceso.RegistrarEvidenciaInboundCommandHandler", "IEvidenciaInboundRepository"),
        ("ContratosAcceso.RegistrarEvidenciaInboundCommandHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.RegistrarEvidenciaInboundCommandHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.RegistrarEvidenciaInboundCommandHandler", "IEmpresasQueryContext"),
        // B-22: el veredicto previo valida el tipo del catálogo propio, como el registro de la evidencia.
        ("ContratosAcceso.RegistrarVeredictoInboundCommandHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.DecidirRevalidacionInboundCommandHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.DecidirRevalidacionInboundCommandHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.DecidirRevalidacionInboundCommandHandler", "IRevalidacionInboundRepository"),
        ("ContratosAcceso.RegistrarVeredictoInboundCommandHandler", "IPlantillasRequisitosQueryContext"),
        // B-22: el veredicto previo vive junto a la evidencia (Domain.Inbound.EvidenciasInbound), como IEvidenciaInboundRepository.
        // Lo escriben su alta, su Deshacer, su descarte y la materialización, que lo relee con su fila bloqueada.
        ("ContratosAcceso.RegistrarVeredictoInboundCommandHandler", "IVeredictoInboundRepository"),
        ("ContratosAcceso.CerrarVeredictoInboundCommandHandler", "IVeredictoInboundRepository"),
        ("ContratosAcceso.DeshacerVeredictoInboundCommandHandler", "IVeredictoInboundRepository"),
        ("ContratosAcceso.MaterializarVeredictosInboundCommandHandler", "IVeredictoInboundRepository"),
        ("ContratosAcceso.RegistrarEvidenciaInboundCommandHandler", "IVeredictoInboundRepository"),
        ("ContratosAcceso.RechazarEvidenciaInboundCommandHandler", "IEvidenciaInboundRepository"),
        ("ContratosAcceso.ValidarEvidenciaInboundCommandHandler", "IEvidenciaInboundRepository"),
        ("ContratosAcceso.ObtenerEvidenciasInboundQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.ObtenerEvidenciaInboundPorIdQueryHandler", "ITiposDocumentoQueryContext"),
        // Aptos hoy del Centro: cruza las evidencias con los requisitos que bloquean (plantillas del Centro y exigencias del
        // Cliente empresarial) y con el nombre y la tolerancia efectiva (R-6) del tipo de documento. Todo es del Tenant del
        // Cliente empresarial; no lee nada de otro Tenant.
        ("ContratosAcceso.ObtenerAptosHoyDelCentroQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerAptosHoyDelCentroQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.ContarAutorizacionesHoyQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ContarAutorizacionesHoyQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.BuscarTrabajadoresConAccesoQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.BuscarTrabajadoresConAccesoQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.PrepararExpedienteInspeccionInboundQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.PrepararImpresionAptosHoyQueryHandler", "ICentrosQueryContext"),
        ("ContratosAcceso.PrepararImpresionAptosHoyQueryHandler", "IEmpresasQueryContext"),
        // Informe de cumplimiento (IN-53a): el mismo valorador de requisitos que «Aptos hoy» (plantillas y tipos), más el nombre
        // del Centro y de la Empresa contratista local de cada fila, solo para pintar.
        // B-42 agrega las marcas No aplica y las decisiones por nivel sin identificar personas.
        ("ContratosAcceso.ObtenerRendimientoTceQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerRendimientoTceQueryHandler", "ILineaInboundQueryContext"),
        ("ContratosAcceso.ObtenerInformeCumplimientoInboundQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerInformeCumplimientoInboundQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.ObtenerInformeCumplimientoInboundQueryHandler", "IEmpresasQueryContext"),
        ("ContratosAcceso.ObtenerInformeCumplimientoInboundQueryHandler", "ICentrosQueryContext"),
        ("ContratosAcceso.ObtenerPreviaDocumentalPagoQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerPreviaDocumentalPagoQueryHandler", "ITiposDocumentoQueryContext"),
        // IN-10. El mismo valorador del informe proyecta los requisitos a la fecha de renovación.
        ("ContratosAcceso.ObtenerPrevisionAccesoInboundQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerPrevisionAccesoInboundQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.ObtenerPreviaAportacionAsistidaQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerPreviaAportacionAsistidaQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.ObtenerPrevisionRenovacionInboundQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerPrevisionRenovacionInboundQueryHandler", "ITiposDocumentoQueryContext"),
        // Selector de reclamación (IN-52a): la misma valoración de requisitos que el informe, y la razón social de cada Empresa
        // contratista local, solo para agrupar.
        // La previa resuelve las capas vigentes y descarta tipos reservados antes de contar originales.
        ("ContratosAcceso.ObtenerImpactoRequisitoInboundQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerImpactoRequisitoInboundQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.ObtenerPreviaEdicionGeneralQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerPreviaEdicionGeneralQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.ObtenerPreviaEdicionGeneralQueryHandler", "ICatalogoBaseQueryContext"),
        ("ContratosAcceso.AplicarEdicionGeneralCommandHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.AplicarEdicionGeneralCommandHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.AplicarEdicionGeneralCommandHandler", "ICatalogoBaseQueryContext"),
        ("ContratosAcceso.AplicarEdicionGeneralCommandHandler", "IPlantillaRequisitosRepository"),
        ("ContratosAcceso.AplicarEdicionGeneralCommandHandler", "IRevalidacionInboundRepository"),
        ("ContratosAcceso.ObtenerReclamacionRequisitosInboundQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerReclamacionRequisitosInboundQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.ObtenerReclamacionRequisitosInboundQueryHandler", "IEmpresasQueryContext"),
        // Simulador «qué se le pedirá» (IN-08): la misma resolución de requisitos que la aptitud (plantillas y tipos), y el Cliente
        // empresarial del Centro cuando el contrato es hipotético y todavía no existe. El catálogo base, solo lectura: el fundamento
        // del requisito que adopta cada nivel (la base normativa cuando el requisito de la plantilla no cita ninguna) y, en un
        // contrato hipotético, que cada Actividad y riesgo sigan activos, como al añadirlos a un contrato.
        ("ContratosAcceso.ObtenerQueSeLePediraInboundQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerQueSeLePediraInboundQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.ObtenerQueSeLePediraInboundQueryHandler", "ICentrosQueryContext"),
        ("ContratosAcceso.ObtenerQueSeLePediraInboundQueryHandler", "ICatalogoBaseQueryContext"),
        // «No aplica» de un requisito en un contrato (B-16): escribe la excepción (Requisitos), lee el requisito de una plantilla
        // visible al que apunta y los «No aplica» vigentes del contrato (Q12), y comprueba que el documento de respaldo es un
        // Documento operativo del Cliente empresarial del contrato (D-23). Todo es del Tenant TCE; no lee nada de otro Tenant.
        ("ContratosAcceso.MarcarNoAplicaRequisitoCommandHandler", "IExcepcionRequisitoRepository"),
        ("ContratosAcceso.MarcarNoAplicaRequisitoCommandHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.MarcarNoAplicaRequisitoCommandHandler", "IDocumentosQueryContext"),
        ("ContratosAcceso.EditarNoAplicaRequisitoCommandHandler", "IExcepcionRequisitoRepository"),
        ("ContratosAcceso.EditarNoAplicaRequisitoCommandHandler", "IDocumentosQueryContext"),
        // Lectura de «No aplica» de un contrato (B-11): los requisitos de plantillas visibles que alcanzan al contrato (el mismo
        // universo que Marcar), sus «No aplica» vigentes y el nombre de su tipo de documento. Todo del Tenant TCE.
        ("ContratosAcceso.ObtenerRequisitosNoAplicaContratoQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerRequisitosNoAplicaContratoQueryHandler", "ITiposDocumentoQueryContext"),
        // Y el tipo del Documento de respaldo de cada «No aplica» vigente, resuelto por Id aunque se haya sustituido.
        ("ContratosAcceso.ObtenerRequisitosNoAplicaContratoQueryHandler", "IDocumentosQueryContext"),
        // Y el nombre de la Actividad o del riesgo de la capa, del catálogo base, que es común a todos los Tenants.
        ("ContratosAcceso.ObtenerRequisitosNoAplicaContratoQueryHandler", "ICatalogoBaseQueryContext"),
        // Respaldos elegibles de un «No aplica» (D-23, DL 2026-12-10): los Documentos operativos del Cliente empresarial del
        // contrato que Marcar y Editar aceptan (RespaldoNoAplica.Candidatos) y el nombre de su tipo. Todo del Tenant TCE.
        ("ContratosAcceso.ObtenerRespaldosNoAplicaContratoQueryHandler", "IDocumentosQueryContext"),
        ("ContratosAcceso.ObtenerRespaldosNoAplicaContratoQueryHandler", "ITiposDocumentoQueryContext"),
        // Lee el catálogo de tipos de documento del Tenant TCE para ofrecer los elegibles en un contrato de acceso visible.
        ("ContratosAcceso.ObtenerTiposDocumentoParaIncluirQueryHandler", "ITiposDocumentoQueryContext"),
        // En el alta el contrato aún no existe: el Cliente empresarial del Centro decide el alcance de quien pregunta.
        ("ContratosAcceso.ObtenerTiposDocumentoParaIncluirQueryHandler", "ICentrosQueryContext"),
        // Cola de validación de la demo mínima (DECISION_LOG 2026-11-17, opción b): nombra el tipo del catálogo propio, la
        // Empresa contratista local y el Centro de cada contrato, solo para pintar la fila.
        ("ContratosAcceso.ObtenerColaValidacionInboundQueryHandler", "ITiposDocumentoQueryContext"),
        // El criterio de aceptación del documento abierto sale de los requisitos del Tenant TCE que cubre su tipo.
        ("ContratosAcceso.ObtenerCriterioAceptacionInboundQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerCriterioAceptacionInboundQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.ObtenerDecisionesRevalidacionQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.ObtenerDecisionesRevalidacionQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerColaValidacionInboundQueryHandler", "IPlantillasRequisitosQueryContext"),
        ("ContratosAcceso.ObtenerColaValidacionInboundQueryHandler", "IEmpresasQueryContext"),
        ("ContratosAcceso.ObtenerColaValidacionInboundQueryHandler", "ICentrosQueryContext"),
        // Las decisiones sin aplicar: el nombre del tipo y el del Centro, solo para pintar la fila.
        ("ContratosAcceso.ObtenerVeredictosSinAplicarInboundQueryHandler", "ITiposDocumentoQueryContext"),
        ("ContratosAcceso.ObtenerVeredictosSinAplicarInboundQueryHandler", "ICentrosQueryContext"),
        // Filas de los contratos de acceso (ResolutorContratosAcceso): nombre y CIF de la Empresa contratista, nombre del
        // Centro y del Cliente empresarial de cada contrato visible, solo para pintar la fila. Se leen dentro de la petición
        // Inbound porque las Queries del Núcleo no abren el ámbito Inbound y con ese papel volvían vacías.
        ("ContratosAcceso.ObtenerDatosDeFilasContratoAccesoQueryHandler", "IEmpresasQueryContext"),
        ("ContratosAcceso.ObtenerDatosDeFilasContratoAccesoQueryHandler", "ICentrosQueryContext"),
        // Configuración de Inbound del Tenant TCE (IN-40b): la entidad vive en Domain.Inbound.Configuracion y las
        // peticiones en Application.Inbound.ConfiguracionTenant, fuera de la carpeta del área clasificada Configuracion del
        // núcleo porque llevan la marca ContratosAcceso (AreaDelEncargoPorTipoTests). Es la misma feature con dos nombres.
        ("ConfiguracionTenant.CambiarAltaSubcontratacionCommandHandler", "IConfiguracionInboundTenantRepository"),
        ("ConfiguracionTenant.CambiarPlazoRegistrosAccesoCommandHandler", "IConfiguracionInboundTenantRepository"),
        ("ConfiguracionTenant.CambiarInterruptorCadenaInboundCommandHandler", "IConfiguracionInboundTenantRepository"),
        // La preparación de un Centro vigente requiere una instantánea de lectura aun antes del primer contrato.
        ("ConfiguracionCentro.ObtenerPreparacionCentroQueryHandler", "IContratosAccesoQueryContext"),
        // Plantillas de requisitos del Tenant TCE (B-14): un requisito se acredita con un Tipo de documento del catálogo
        // propio y puede adoptar un requisito del catálogo base; el alta comprueba que la Actividad, el riesgo, el Centro o
        // la Empresa Cliente empresarial existen, solo por su Id. El requisito propio crea su Tipo de documento.
        ("Requisitos.AnadirRequisitoAPlantillaCommandHandler", "ICatalogoBaseQueryContext"),
        ("Requisitos.AnadirRequisitoAPlantillaCommandHandler", "ITipoDocumentoRepository"),
        ("Requisitos.EditarRequisitoPlantillaCommandHandler", "ICatalogoBaseQueryContext"),
        ("Requisitos.EditarRequisitoPlantillaCommandHandler", "ITipoDocumentoRepository"),
        ("Requisitos.CrearPlantillaRequisitosCommandHandler", "ICatalogoBaseQueryContext"),
        ("Requisitos.CrearPlantillaRequisitosCommandHandler", "ICentrosQueryContext"),
        ("Requisitos.CrearPlantillaRequisitosCommandHandler", "IEmpresasQueryContext"),
        // Al copiar requisitos se comprueba cada tipo vigente igual que en el alta individual.
        ("Requisitos.CrearPlantillaRequisitosCommandHandler", "ITipoDocumentoRepository"),
        ("Requisitos.CrearRequisitoPropioCommandHandler", "ITipoDocumentoRepository"),
        // Equivalencia entre documentos (IN-07): el tipo de documento del catálogo propio que cubre el requisito.
        ("Requisitos.CrearEquivalenciaDocumentalCommandHandler", "ITipoDocumentoRepository"),
        // Ajustes de requisito por contrato (B15b-5): la autoridad es la del contrato de acceso que se ajusta, y una inclusión o
        // una modificación se acredita con un Tipo de documento del catálogo propio, como un requisito de plantilla.
        ("Requisitos.AcabarAjusteRequisitoContratoCommandHandler", "IContratoAccesoRepository"),
        ("Requisitos.AnularAjusteRequisitoContratoCommandHandler", "IContratoAccesoRepository"),
        ("Requisitos.CambiarAjusteRequisitoContratoCommandHandler", "IContratoAccesoRepository"),
        ("Requisitos.CambiarAjusteRequisitoContratoCommandHandler", "IContratosAccesoQueryContext"),
        ("Requisitos.CambiarAjusteRequisitoContratoCommandHandler", "ITipoDocumentoRepository"),
        ("Requisitos.CrearAjusteRequisitoContratoCommandHandler", "IContratoAccesoRepository"),
        ("Requisitos.CrearAjusteRequisitoContratoCommandHandler", "IContratosAccesoQueryContext"),
        ("Requisitos.CrearAjusteRequisitoContratoCommandHandler", "ITipoDocumentoRepository"),
        // Actividades del contrato de acceso (B15b-5): la Actividad que se añade es del catálogo base, solo por su Id.
        ("ContratosAcceso.CrearContratoAccesoCommandHandler", "ICatalogoBaseQueryContext"),
        ("ContratosAcceso.AnadirActividadContratoCommandHandler", "ICatalogoBaseQueryContext"),
        ("ContratosAcceso.GestionarRiesgoContratoCommandHandler", "ICatalogoBaseQueryContext"),
        ("ContratosAcceso.ObtenerRiesgosContratoQueryHandler", "ICatalogoBaseQueryContext"),
        // «¿Es alguno de estos?» (D-28): compara con los Tipos de documento y sus alias y con el catálogo base.
        ("Requisitos.BuscarRequisitosParecidosQueryHandler", "ICatalogoBaseQueryContext"),
        ("Requisitos.BuscarRequisitosParecidosQueryHandler", "ITiposDocumentoQueryContext"),
        // Requisitos documentales de un evento: el Tipo de Documento se valida y se nombra desde su lectura.
        ("Proyectos.AnadirRequisitoEventoCommandHandler", "ITiposDocumentoQueryContext"),
        ("Proyectos.ObtenerRequisitosEventoQueryHandler", "ITiposDocumentoQueryContext"),
        // Al copiar requisitos de otro evento o de una plantilla, un tipo archivado pasa a su sustituto (catálogo 2026-10-17).
        ("Proyectos.CrearProyectoCommandHandler", "ITiposDocumentoQueryContext"),
        ("Proyectos.ObtenerProyectoPorIdQueryHandler", "ICentrosQueryContext"),
        ("Proyectos.ObtenerProyectoPorIdQueryHandler", "IClientesQueryContext"),
        ("Proyectos.ObtenerProyectoPorIdQueryHandler", "IDocumentosQueryContext"),
        ("Proyectos.ObtenerProyectoPorIdQueryHandler", "ITrabajadoresQueryContext"),
        ("Proyectos.ObtenerProyectosParaSelectorQueryHandler", "ICentrosQueryContext"),
        ("Proyectos.ObtenerProyectosParaSelectorQueryHandler", "IClientesQueryContext"),
        ("Proyectos.ObtenerProyectosQueryHandler", "ICentrosQueryContext"),
        // Nombres de los técnicos activos de cada fila del listado: el mismo cruce Proyectos → Trabajadores
        // que ya tiene ObtenerTecnicosProyectoQueryHandler, en una sola consulta para toda la lista.
        ("Proyectos.ObtenerProyectosQueryHandler", "ITrabajadoresQueryContext"),
        ("Proyectos.ObtenerTecnicosProyectoQueryHandler", "ITrabajadoresQueryContext"),
        // Lecturas derivadas del Proyecto: empleadores de técnicos activos
        // y Visitas en su periodo. Contexts de lectura con Tenant propietario y alcance.
        ("Proyectos.ObtenerEmpresasProyectoQueryHandler", "ICentrosQueryContext"),
        ("Proyectos.ObtenerEmpresasProyectoQueryHandler", "IEmpresasQueryContext"),
        ("Proyectos.ObtenerEmpresasProyectoQueryHandler", "ITrabajadoresQueryContext"),
        ("Proyectos.ObtenerVisitasProyectoQueryHandler", "ICentrosQueryContext"),
        ("Proyectos.ObtenerVisitasProyectoQueryHandler", "IVisitasQueryContext"),
        // Vehículos de las Empresas empleadoras del Proyecto (no hay relación Vehículo-Proyecto): misma derivación
        // que Empresas del Proyecto, más la lectura de Vehículos con el alcance de Vehículos visibles.
        ("Proyectos.ObtenerVehiculosProyectoQueryHandler", "ICentrosQueryContext"),
        ("Proyectos.ObtenerVehiculosProyectoQueryHandler", "IEmpresasQueryContext"),
        ("Proyectos.ObtenerVehiculosProyectoQueryHandler", "ITrabajadoresQueryContext"),
        ("Proyectos.ObtenerVehiculosProyectoQueryHandler", "IVehiculosQueryContext"),

        ("Reclamaciones.EnviarReclamacionCommandHandler", "IAsignacionesQueryContext"),
        ("Reclamaciones.EnviarReclamacionCommandHandler", "ICentrosQueryContext"),
        ("Reclamaciones.EnviarReclamacionCommandHandler", "IClientesQueryContext"),
        ("Reclamaciones.EnviarReclamacionCommandHandler", "IDocumentosQueryContext"),
        ("Reclamaciones.EnviarReclamacionCommandHandler", "ITiposDocumentoQueryContext"),
        ("Reclamaciones.EnviarReclamacionCommandHandler", "ITrabajadoresQueryContext"),
        ("Reclamaciones.EnviarReclamacionEmpresaCommandHandler", "IDocumentosQueryContext"),
        ("Reclamaciones.EnviarReclamacionEmpresaCommandHandler", "ITiposDocumentoQueryContext"),
        // «Gestionar» a la Empresa empleadora (2026-10-18): revalida el mismo join reclamable que EnviarReclamacionCommandHandler
        // (Documento, Trabajador, Tipo, Asignación activa, Centro con gestión CAE) y lee la Empresa titular, sin el Cliente.
        ("Reclamaciones.EnviarReclamacionEmpresaEmpleadoraCommandHandler", "IAsignacionesQueryContext"),
        ("Reclamaciones.EnviarReclamacionEmpresaEmpleadoraCommandHandler", "ICentrosQueryContext"),
        ("Reclamaciones.EnviarReclamacionEmpresaEmpleadoraCommandHandler", "IDocumentosQueryContext"),
        ("Reclamaciones.EnviarReclamacionEmpresaEmpleadoraCommandHandler", "IEmpresasQueryContext"),
        ("Reclamaciones.EnviarReclamacionEmpresaEmpleadoraCommandHandler", "ITiposDocumentoQueryContext"),
        ("Reclamaciones.EnviarReclamacionEmpresaEmpleadoraCommandHandler", "ITrabajadoresQueryContext"),
        ("Reclamaciones.ObtenerLoteReclamacionEmpresaQueryHandler", "IConfiguracionQueryContext"),
        ("Reclamaciones.ObtenerLoteReclamacionEmpresaQueryHandler", "IDocumentosQueryContext"),
        ("Reclamaciones.ObtenerLoteReclamacionEmpresaQueryHandler", "ITiposDocumentoQueryContext"),
        ("Reclamaciones.ObtenerLoteReclamacionQueryHandler", "IAsignacionesQueryContext"),
        ("Reclamaciones.ObtenerLoteReclamacionQueryHandler", "ICentrosQueryContext"),
        ("Reclamaciones.ObtenerLoteReclamacionQueryHandler", "IClientesQueryContext"),
        ("Reclamaciones.ObtenerLoteReclamacionQueryHandler", "IConfiguracionQueryContext"),
        ("Reclamaciones.ObtenerLoteReclamacionQueryHandler", "IDocumentosQueryContext"),
        ("Reclamaciones.ObtenerLoteReclamacionQueryHandler", "ITiposDocumentoQueryContext"),
        ("Reclamaciones.ObtenerLoteReclamacionQueryHandler", "ITrabajadoresQueryContext"),
        // Reclamación preventiva de Empresa 360 (2026-10-19): ofrece los Centros con gestión CAE donde la Empresa tiene Trabajadores
        // con Asignación activa, con el mismo alcance que ObtenerLoteReclamacionQueryHandler, y las sedes y Oficios de la Empresa.
        ("Reclamaciones.ObtenerReclamacionPreventivaEmpresaQueryHandler", "IAsignacionesQueryContext"),
        ("Reclamaciones.ObtenerReclamacionPreventivaEmpresaQueryHandler", "ICentrosQueryContext"),
        ("Reclamaciones.ObtenerReclamacionPreventivaEmpresaQueryHandler", "IEmpresasQueryContext"),
        ("Reclamaciones.ObtenerReclamacionPreventivaEmpresaQueryHandler", "ITrabajadoresQueryContext"),
        // Reclamación por acceso (2026-10-19): solo cuentan los Trabajadores pedidos que son de la Empresa (Trabajador.EmpresaId).
        ("Reclamaciones.ObtenerReclamacionPorAccesoQueryHandler", "ITrabajadoresQueryContext"),
        // Lo que el Centro exige de la propia Empresa (2026-10-21: lo exigido, no solo lo que bloquea): Centro con gestión CAE,
        // Asignación activa de alguno de los Trabajadores elegidos y ResolucionTipoDocumentoCentro sobre los tipos de ámbito Empresa.
        ("Reclamaciones.ObtenerReclamacionPorAccesoQueryHandler", "IAsignacionesQueryContext"),
        ("Reclamaciones.ObtenerReclamacionPorAccesoQueryHandler", "ICentrosQueryContext"),
        ("Reclamaciones.ObtenerReclamacionPorAccesoQueryHandler", "ITiposDocumentoQueryContext"),
        // «Pendiente de subir a plataformas» de Empresa 360 (2026-10-19): acota lo bloqueante por Centro a los Trabajadores de la
        // Empresa y a sus filtros de Delegación y Oficio, que solo conoce el catálogo de Trabajadores.
        ("Reclamaciones.ObtenerPendientesDeSubirAPlataformaEmpresaQueryHandler", "ITrabajadoresQueryContext"),
        ("Reclamaciones.ObtenerReclamacionesEnviadasQueryHandler", "IClientesQueryContext"),
        ("Reclamaciones.ObtenerReclamacionesEnviadasQueryHandler", "IComunicacionesQueryContext"),
        ("Reclamaciones.ObtenerReclamacionesSinRespuestaQueryHandler", "IClientesQueryContext"),
        ("Reclamaciones.ObtenerReclamacionesSinRespuestaQueryHandler", "IComunicacionesQueryContext"),
        ("Reportes.GenerarInformeVigenciaQueryHandler", "IAsignacionesQueryContext"),
        ("Reportes.GenerarInformeVigenciaQueryHandler", "ICentrosQueryContext"),
        ("Reportes.GenerarInformeVigenciaQueryHandler", "IClientesQueryContext"),
        ("Reportes.GenerarInformeVigenciaQueryHandler", "IConfiguracionQueryContext"),
        ("Reportes.GenerarInformeVigenciaQueryHandler", "IDocumentosQueryContext"),
        ("Reportes.GenerarInformeVigenciaQueryHandler", "IEmpresasQueryContext"),
        ("Reportes.GenerarInformeVigenciaQueryHandler", "ISubcontratasQueryContext"),
        ("Reportes.GenerarInformeVigenciaQueryHandler", "ITiposDocumentoQueryContext"),
        ("Reportes.GenerarInformeVigenciaQueryHandler", "ITrabajadoresQueryContext"),
        ("Reportes.GenerarInformeAsignacionesQueryHandler", "IAsignacionesQueryContext"),
        ("Reportes.GenerarInformeAsignacionesQueryHandler", "ICentrosQueryContext"),
        ("Reportes.GenerarInformeAsignacionesQueryHandler", "IClientesQueryContext"),
        ("Reportes.GenerarInformeAsignacionesQueryHandler", "ITrabajadoresQueryContext"),
        ("Subcontratas.CrearSubcontrataCommandHandler", "IClientesQueryContext"),
        ("Subcontratas.CrearSubcontrataCommandHandler", "IEmpresasQueryContext"),
        ("Subcontratas.EditarSubcontrataCommandHandler", "IClientesQueryContext"),
        ("Subcontratas.EditarSubcontrataCommandHandler", "IEmpresasQueryContext"),
        // F4 — misma doble escritura transitoria de arriba.
        ("Subcontratas.CrearSubcontrataCommandHandler", "IRelacionEmpresarialRepository"),
        ("Subcontratas.EditarSubcontrataCommandHandler", "IRelacionEmpresarialRepository"),
        // D3 (DN-7) dentro de lo que abre D5: restaurar una Subcontrata con Clientes empresariales vigentes se cierra al
        // Tenant TEC sin línea Outbound, como RestaurarEmpresaCommandHandler; solo lee si tiene alguno.
        ("Subcontratas.RestaurarSubcontrataCommandHandler", "IRelacionEmpresarialRepository"),
        ("Subcontratas.ObtenerCentrosConActividadDeSubcontrataQueryHandler", "IAsignacionesQueryContext"),
        ("Subcontratas.ObtenerCentrosConActividadDeSubcontrataQueryHandler", "ICentrosQueryContext"),
        ("Subcontratas.ObtenerCentrosConActividadDeSubcontrataQueryHandler", "IClientesQueryContext"),
        ("Subcontratas.ObtenerCentrosConActividadDeSubcontrataQueryHandler", "ITrabajadoresQueryContext"),
        // El lote de varias Subcontratas: la misma derivación que la de una (que lo delega en él), con sus mismos contextos.
        ("Subcontratas.ObtenerCentrosConActividadDeSubcontratasQueryHandler", "IAsignacionesQueryContext"),
        ("Subcontratas.ObtenerCentrosConActividadDeSubcontratasQueryHandler", "ICentrosQueryContext"),
        ("Subcontratas.ObtenerCentrosConActividadDeSubcontratasQueryHandler", "IEmpresasQueryContext"),
        ("Subcontratas.ObtenerCentrosConActividadDeSubcontratasQueryHandler", "ITrabajadoresQueryContext"),
        ("Subcontratas.ObtenerSupervisionSubcontrataQueryHandler", "IAsignacionesQueryContext"),
        ("Subcontratas.ObtenerSupervisionSubcontrataQueryHandler", "ICentrosQueryContext"),
        ("Subcontratas.ObtenerSupervisionSubcontrataQueryHandler", "IClientesQueryContext"),
        ("Subcontratas.ObtenerSupervisionSubcontrataQueryHandler", "IConfiguracionQueryContext"),
        // Voluntarios inactivos (sin evento vigente ni futuro) no cuentan como personal para la serie documental (2026-10-16).
        ("Subcontratas.ObtenerSupervisionSubcontrataQueryHandler", "IProyectosQueryContext"),
        ("Subcontratas.ObtenerSupervisionSubcontrataQueryHandler", "ITiposDocumentoQueryContext"),
        ("Subcontratas.ObtenerSupervisionSubcontrataQueryHandler", "ITrabajadoresQueryContext"),
        ("Subcontratas.ObtenerTrabajadoresDocumentacionPorSubcontrataQueryHandler", "IAsignacionesQueryContext"),
        // P1-X2: un Centro sin gestión CAE no exige nada al personal de la subcontrata (CentrosSinGestionCae).
        ("Subcontratas.ObtenerTrabajadoresDocumentacionPorSubcontrataQueryHandler", "ICentrosQueryContext"),
        ("Subcontratas.ObtenerTrabajadoresDocumentacionPorSubcontrataQueryHandler", "IConfiguracionQueryContext"),
        ("Subcontratas.ObtenerTrabajadoresDocumentacionPorSubcontrataQueryHandler", "IDocumentosQueryContext"),
        ("Subcontratas.ObtenerTrabajadoresDocumentacionPorSubcontrataQueryHandler", "ITiposDocumentoQueryContext"),
        ("Subcontratas.ObtenerTrabajadoresDocumentacionPorSubcontrataQueryHandler", "ITrabajadoresQueryContext"),
        // Mismo universo que CalculoEstadoSubcontrataService: voluntarios inactivos y requisitos de los eventos futuros o vigentes (2026-10-16).
        ("Subcontratas.ObtenerTrabajadoresDocumentacionPorSubcontrataQueryHandler", "IProyectosQueryContext"),
        ("Subcontratas.ObtenerTrabajadoresDocumentacionPorSubcontrataQueryHandler", "IRequisitosEventoQueryContext"),
        ("Subcontratas.RegistrarVerificacionExternaSubcontrataCommandHandler", "ICentrosQueryContext"),
        // Revisión Codex 2026-09-11: el Centro tiene que estar en una RelacionEmpresarial
        // vigente de esta Subcontrata, mismo criterio que CentrosSeleccionables de
        // ObtenerSupervisionSubcontrataQuery.
        ("Subcontratas.RegistrarVerificacionExternaSubcontrataCommandHandler", "IEmpresasQueryContext"),
        ("Subcontratas.RegistrarVerificacionExternaSubcontrataCommandHandler", "ITiposDocumentoQueryContext"),
        ("Telemetria.ObtenerTiempoGestionConversacionQueryHandler", "IConfiguracionQueryContext"),
        // El tramo lleva el Cliente empresarial del hilo: su versión se compara al guardar.
        ("Telemetria.RegistrarTramoGestionCommandHandler", "IConversacionRepository"),
        ("Telemetria.RegistrarTramoGestionCommandHandler", "IConfiguracionQueryContext"),
        ("Tenants.AbrirAccesoSoporteCommandHandler", "IRegistroActividadSoporteRepository"),
        ("Tenants.CerrarAccesoSoporteCommandHandler", "IRegistroActividadSoporteRepository"),
        ("Tenants.CrearClienteDeleganteCommandHandler", "IParametroSistemaRepository"),
        ("Tenants.CrearOperadorCaeExternoCommandHandler", "IParametroSistemaRepository"),
        ("Tenants.CrearTenantPropietarioDeOperadorCaeExternoCommandHandler", "IParametroSistemaRepository"),
        ("TiposDocumento.ActualizarDeteccionTrabajadoresGlobalCommandHandler", "ITipoDocumentoRepository"),
        ("TiposDocumento.ActualizarLecturaIaClienteCommandHandler", "IClientesQueryContext"),
        ("TiposDocumento.ActualizarLecturaIaClienteCommandHandler", "IConfiguracionIaDocumentoClienteRepository"),
        ("TiposDocumento.ActualizarLecturaIaGlobalCommandHandler", "ITipoDocumentoRepository"),
        // Tipo de documento 360: el estado de un tipo se pinta por Trabajador y Centro, con el nombre de su Empresa y las fechas de su documento.
        ("TiposDocumento.ObtenerEstadoTipoDocumentoQueryHandler", "ICentrosQueryContext"),
        ("TiposDocumento.ObtenerEstadoTipoDocumentoQueryHandler", "IDocumentosQueryContext"),
        ("TiposDocumento.ObtenerEstadoTipoDocumentoQueryHandler", "IEmpresasQueryContext"),
        ("TiposDocumento.ObtenerEstadoTipoDocumentoQueryHandler", "ITrabajadoresQueryContext"),
        // La tolerancia por defecto del Cliente empresarial (Empresa contraparte) vive junto a los Tipos; se comprueba el alcance como en la lectura por IA.
        ("TiposDocumento.EstablecerToleranciaClienteEmpresarialCommandHandler", "IToleranciaDocumentoClienteEmpresarialRepository"),
        ("TiposDocumento.ActualizarPerfilDocumentoOficialGlobalCommandHandler", "ITipoDocumentoRepository"),
        ("TiposDocumento.ActualizarVerificacionIaGlobalCommandHandler", "ITipoDocumentoRepository"),
        ("TiposDocumento.FijarPlazoRetencionTipoDocumentoCommandHandler", "ITipoDocumentoRepository"),
        ("TiposDocumento.CrearTipoDocumentoCommandHandler", "ICentrosQueryContext"),
        ("TiposDocumento.CrearTipoDocumentoCommandHandler", "ITipoDocumentoCentroRepository"),
        ("TiposDocumento.CrearTipoDocumentoCommandHandler", "ITipoDocumentoRepository"),
        ("TiposDocumento.EditarTipoDocumentoCommandHandler", "ICentrosQueryContext"),
        ("TiposDocumento.EditarTipoDocumentoCommandHandler", "ITipoDocumentoCentroRepository"),
        ("TiposDocumento.EditarTipoDocumentoCommandHandler", "ITipoDocumentoRepository"),
        ("TiposDocumento.ObtenerTiposDocumentoQueryHandler", "ICentrosQueryContext"),
        ("Trabajadores.CrearTrabajadorCommandHandler", "IEmpresasQueryContext"),
        ("Trabajadores.ImportarTrabajadoresTecCommandHandler", "IEmpresasQueryContext"),
        ("Trabajadores.CrearTrabajadorCommandHandler", "ISubcontratasQueryContext"),
        ("Trabajadores.EliminarTrabajadorCommandHandler", "IAsignacionRepository"),
        ("Trabajadores.EliminarTrabajadoresCommandHandler", "IAsignacionRepository"),
        ("Trabajadores.ObtenerDeteccionesPendientesQueryHandler", "IEmpresasQueryContext"),
        // Listados de una Empresa (Documento y su Tipo) cuyo último análisis de personal falló.
        ("Trabajadores.ObtenerAnalisisFallidosPorEmpresaQueryHandler", "IDocumentosQueryContext"),
        ("Trabajadores.ObtenerAnalisisFallidosPorEmpresaQueryHandler", "ITiposDocumentoQueryContext"),
        ("Trabajadores.ObtenerAnalisisFallidosPorEmpresaQueryHandler", "ITrabajoAnalisisDocumentoRepository"),
        ("Trabajadores.ObtenerDeteccionesPorEmpresaQueryHandler", "IAsignacionesQueryContext"),
        ("Trabajadores.ObtenerDocumentacionPorCentroDeTrabajadorQueryHandler", "IAsignacionesQueryContext"),
        ("Trabajadores.ObtenerDocumentacionPorCentroDeTrabajadorQueryHandler", "ICentrosQueryContext"),
        ("Trabajadores.ObtenerDocumentacionPorCentroDeTrabajadorQueryHandler", "IClientesQueryContext"),
        ("Trabajadores.ObtenerDocumentacionPorCentroDeTrabajadorQueryHandler", "IConfiguracionQueryContext"),
        ("Trabajadores.ObtenerDocumentacionPorCentroDeTrabajadorQueryHandler", "IDocumentosQueryContext"),
        ("Trabajadores.ObtenerDocumentacionPorCentroDeTrabajadorQueryHandler", "ITiposDocumentoQueryContext"),
        // Módulo 8 § 4.1 (2026-09-17): mismo motivo que Empresas.ObtenerEmpresasQueryHandler arriba.
        // Opciones de la pastilla «Empresa» de /trabajadores: los empleadores de los Trabajadores visibles.
        ("Trabajadores.ObtenerEmpleadoresDeTrabajadoresVisiblesQueryHandler", "IEmpresasQueryContext"),
        // Filtro «Centro» de /trabajadores: Trabajadores con una Asignación activa en ese Centro (lectura, EXISTS
        // correlacionado en la misma consulta). Solo estrecha: se compone con el alcance.
        ("Trabajadores.ObtenerTrabajadoresQueryHandler", "IAsignacionesQueryContext"),
        ("Trabajadores.ObtenerTrabajadoresQueryHandler", "IConfiguracionQueryContext"),
        ("Trabajadores.ObtenerTrabajadoresQueryHandler", "IDocumentosQueryContext"),
        ("Trabajadores.ObtenerTrabajadoresQueryHandler", "IEmpresasQueryContext"),
        ("Trabajadores.ObtenerTrabajadoresQueryHandler", "ISubcontratasQueryContext"),
        // Filtro e indicador de voluntario inactivo (tipo de contratación, 2026-10-16).
        ("Trabajadores.ObtenerTrabajadoresQueryHandler", "IProyectosQueryContext"),
        ("Trabajadores.ObtenerTrabajadorPorIdQueryHandler", "IEmpresasQueryContext"),
        // P4 (2026-09-23): sin DNI, la etiqueta del selector desempata homónimos por el empleador
        // (razón social de su Empresa o Subcontrata), proyectado con LEFT JOIN en la misma consulta.
        ("Trabajadores.ObtenerTrabajadoresParaSelectorQueryHandler", "IEmpresasQueryContext"),
        ("Trabajadores.ObtenerTrabajadorPorIdQueryHandler", "ISubcontratasQueryContext"),
        ("Vehiculos.CrearVehiculoCommandHandler", "IEmpresasQueryContext"),
        ("Vehiculos.CrearVehiculoCommandHandler", "ISubcontratasQueryContext"),
        ("Vehiculos.ObtenerVehiculoPorIdQueryHandler", "IEmpresasQueryContext"),
        // Una Empresa eliminada no tiene Vehículos activos: restaurar uno exige la suya activa, y la oferta de restaurarlo la nombra.
        ("Vehiculos.ObtenerVehiculoRestaurableQueryHandler", "IEmpresasQueryContext"),
        ("Vehiculos.RestaurarVehiculoCommandHandler", "IEmpresasQueryContext"),
        ("Vehiculos.ObtenerVehiculoPorIdQueryHandler", "ISubcontratasQueryContext"),
        // Módulo 8 § 4.1 (2026-09-17): mismo motivo que Empresas.ObtenerEmpresasQueryHandler arriba.
        ("Vehiculos.ObtenerVehiculosQueryHandler", "IConfiguracionQueryContext"),
        ("Vehiculos.ObtenerVehiculosQueryHandler", "IDocumentosQueryContext"),
        ("Vehiculos.ObtenerVehiculosQueryHandler", "IEmpresasQueryContext"),
        ("Vehiculos.ObtenerVehiculosQueryHandler", "ISubcontratasQueryContext"),
        ("Visitas.CrearVisitaCommandHandler", "ICentrosQueryContext"),
        ("Visitas.CrearVisitaCommandHandler", "IComunicacionesQueryContext"),
        // La versión de la Conversación de la sugerencia se compara al guardar: reasignada entre medias, no se crea la Visita.
        ("Visitas.CrearVisitaCommandHandler", "IConversacionRepository"),
        ("Visitas.CrearVisitaCommandHandler", "ISugerenciaVisitaCorreoRepository"),
        ("Visitas.CrearVisitaCommandHandler", "ITrabajadoresQueryContext"),
        // S-B-1: crear, editar y añadir desde el panel solo admiten Trabajadores de la Empresa del
        // Centro (o de una Subcontrata con Relación Empresarial vigente con ella) y visibles
        // (TrabajadoresAdmisiblesEnVisita): leen el Centro, los Trabajadores y las Relaciones.
        ("Visitas.CrearVisitaCommandHandler", "IEmpresasQueryContext"),
        // «Cómo se entra aquí» (GD-2b): comprueba que el Centro existe en el ámbito y lee, en una sola instantánea, los
        // mensajes y adjuntos del hilo abrible de la última Visita.
        ("Visitas.ObtenerComoSeEntraEnCentroQueryHandler", "IComunicacionesQueryContext"),
        ("Visitas.ObtenerComoSeEntraEnCentroQueryHandler", "ICentrosQueryContext"),
        // Vista previa de «Crear visita» (decisión de Chris, 2026-11-19): las mismas lecturas que CrearVisita para el Centro y
        // los Trabajadores admisibles; el plan lo calcula PlanAltaVisitaService.
        ("Visitas.ObtenerPlanAltaVisitaQueryHandler", "ICentrosQueryContext"),
        ("Visitas.ObtenerPlanAltaVisitaQueryHandler", "IEmpresasQueryContext"),
        ("Visitas.ObtenerPlanAltaVisitaQueryHandler", "ITrabajadoresQueryContext"),
        ("Visitas.EditarVisitaCommandHandler", "ICentrosQueryContext"),
        ("Visitas.EditarVisitaCommandHandler", "IEmpresasQueryContext"),
        ("Visitas.EditarVisitaCommandHandler", "ITrabajadoresQueryContext"),
        ("Visitas.AnadirTrabajadorAVisitaCommandHandler", "ICentrosQueryContext"),
        ("Visitas.AnadirTrabajadorAVisitaCommandHandler", "IEmpresasQueryContext"),
        ("Visitas.AnadirTrabajadorAVisitaCommandHandler", "ITrabajadoresQueryContext"),
        ("Visitas.ObtenerCandidatosTrabajadorVisitaQueryHandler", "ICentrosQueryContext"),
        ("Visitas.ObtenerCandidatosTrabajadorVisitaQueryHandler", "IEmpresasQueryContext"),
        ("Visitas.ObtenerCandidatosTrabajadorVisitaQueryHandler", "ITrabajadoresQueryContext"),
        ("Visitas.ObtenerDetalleVisitaQueryHandler", "ICentrosQueryContext"),
        ("Visitas.ObtenerDetalleVisitaQueryHandler", "IClientesQueryContext"),
        ("Visitas.ObtenerDetalleVisitaQueryHandler", "IConfiguracionQueryContext"),
        ("Visitas.ObtenerDetalleVisitaQueryHandler", "IEmpresasQueryContext"),
        ("Visitas.ObtenerDetalleVisitaQueryHandler", "ITrabajadoresQueryContext"),
        // Visita 360 enlaza la conversación en la que se pidió la Visita con la misma regla que las visitas anteriores de
        // Centro 360 (ConversacionAbribleDeVisita): la bandeja (ConversacionesVisibles) lee el hilo y su buzón.
        ("Visitas.ObtenerDetalleVisitaQueryHandler", "IComunicacionesQueryContext"),
        ("Visitas.ObtenerDetalleVisitaQueryHandler", "IIntegracionesQueryContext"),
        // P1-X2: el aviso de visita de un Centro sin gestión CAE lee el Centro (nombre,
        // modalidad), las Empresas (proveedora y la de cada Trabajador) y los
        // Trabajadores (solo nombre y apellidos), igual que ObtenerDetalleVisita.
        ("Visitas.ObtenerAvisoVisitaQueryHandler", "ICentrosQueryContext"),
        ("Visitas.ObtenerAvisoVisitaQueryHandler", "IEmpresasQueryContext"),
        ("Visitas.ObtenerAvisoVisitaQueryHandler", "ITrabajadoresQueryContext"),
        // P1-X1: la solicitud de acceso de un Centro gestionado por correo lee el Centro y
        // sus canales (nombre, destinatarios, contacto), la Empresa y los Trabajadores de la
        // Visita (solo nombre, apellidos y razón social), igual que el aviso de P1-X2; la
        // descarga del zip solo lee el Centro y sus canales para decidir si se ofrece.
        ("Visitas.ObtenerSolicitudAccesoCorreoQueryHandler", "ICentrosQueryContext"),
        ("Visitas.ObtenerSolicitudAccesoCorreoQueryHandler", "IEmpresasQueryContext"),
        ("Visitas.ObtenerSolicitudAccesoCorreoQueryHandler", "ITrabajadoresQueryContext"),
        ("Visitas.ObtenerPaqueteDocumentalVisitaQueryHandler", "ICentrosQueryContext"),
        // La marca manual de «documentación gestionada» no se admite en un Centro sin
        // gestión CAE (la columna no tendría dónde pintarla): lee Centro.GestionCae.
        ("Visitas.MarcarDocumentacionGestionadaCommandHandler", "ICentrosQueryContext"),
        ("Visitas.EnviarPaqueteAcreditacionVisitaCommandHandler", "ICentrosQueryContext"),
        ("Visitas.ObtenerDocumentacionVisitaQueryHandler", "ICentrosQueryContext"),
        ("Visitas.ObtenerDocumentacionVisitaQueryHandler", "IConfiguracionQueryContext"),
        ("Visitas.ObtenerDocumentacionVisitaQueryHandler", "IDocumentosQueryContext"),
        ("Visitas.ObtenerDocumentacionVisitaQueryHandler", "IEmpresasQueryContext"),
        ("Visitas.ObtenerDocumentacionVisitaQueryHandler", "ISubcontratasQueryContext"),
        ("Visitas.ObtenerDocumentacionVisitaQueryHandler", "ITiposDocumentoQueryContext"),
        ("Visitas.ObtenerDocumentacionVisitaQueryHandler", "ITrabajadoresQueryContext"),
        ("Visitas.ObtenerVisitaPorIdQueryHandler", "ICentrosQueryContext"),
        ("Visitas.ObtenerVisitaPorIdQueryHandler", "IClientesQueryContext"),
        ("Visitas.ObtenerVisitaPorIdQueryHandler", "IEmpresasQueryContext"),
        ("Visitas.ObtenerVisitasParaCalendarioQueryHandler", "ICentrosQueryContext"),
        ("Visitas.ObtenerVisitasParaCalendarioQueryHandler", "IClientesQueryContext"),
        ("Visitas.ObtenerVisitasQueryHandler", "ICentrosQueryContext"),
        ("Visitas.ObtenerVisitasQueryHandler", "IClientesQueryContext"),
        ("Visitas.ObtenerVisitasQueryHandler", "IConfiguracionQueryContext"),
        ("Visitas.ObtenerVisitasQueryHandler", "IDocumentosQueryContext"),
        ("Visitas.ObtenerVisitasQueryHandler", "IEmpresasQueryContext"),
        ("Visitas.ObtenerVisitasQueryHandler", "ITiposDocumentoQueryContext"),
        // El recuento del listado abre quién entra: nombre y apellidos, como ObtenerDetalleVisita.
        ("Visitas.ObtenerVisitasQueryHandler", "ITrabajadoresQueryContext"),
        // «Anteriores» de Centro 360 nombra a los Trabajadores de cada Visita pasada, acotados a los visibles (ObtenerTrabajadorIdsVisiblesAsync).
        ("Visitas.ObtenerVisitasAnterioresDeCentroQueryHandler", "ITrabajadoresQueryContext"),
        // Y enlaza la conversación de origen solo si quien consulta puede abrirla: la regla de la bandeja (ConversacionesVisibles) lee el hilo y su buzón.
        ("Visitas.ObtenerVisitasAnterioresDeCentroQueryHandler", "IComunicacionesQueryContext"),
        ("Visitas.ObtenerVisitasAnterioresDeCentroQueryHandler", "IIntegracionesQueryContext"),

        // ── Doble escritura de F1 ──────────────────────────────────────────
        //
        // Aparecieron al ampliar el patrón de nombres a los *Writer, y son
        // legítimas: mientras dure la transición, todo comando que cambie el
        // reparto por el modelo antiguo (DelegacionTenant, Cliente.Ejecutivo…)
        // tiene que escribir también las tablas de asignación, en la misma
        // transacción. Esa es la razón de que la feature Operaciones exponga un
        // escritor y no un repositorio: es una operación de mantenimiento de la
        // proyección, no la persistencia de un agregado ajeno.
        //
        // Entradas explícitas, porque valen más que un patrón que no las veía: durante
        // meses fueron referencias cruzadas reales, sin lista y sin ratchet, porque el
        // nombre no acababa en Repository ni QueryContext. CrearCliente y
        // ReasignarEjecutivoCliente salieron de la lista con D-7 (2026-10-02): la
        // referencia EjecutivoUsuarioId ya no escribe carteras.
        ("Tenants.CrearAsignacionOperadorDelegadoCommandHandler", "IAsignacionesOperativasWriter"),
        ("Tenants.CrearClienteDeleganteCommandHandler", "IAsignacionesOperativasWriter"),
        ("Tenants.CrearDelegacionTenantCommandHandler", "IAsignacionesOperativasWriter"),
        ("Tenants.CrearOperadorCaeExternoCommandHandler", "IAsignacionesOperativasWriter"),
        ("Tenants.CrearTenantPropietarioDeOperadorCaeExternoCommandHandler", "IAsignacionesOperativasWriter"),
        ("Tenants.DesactivarDelegacionTenantCommandHandler", "IAsignacionesOperativasWriter"),
        ("Tenants.ReactivarDelegacionTenantCommandHandler", "IAsignacionesOperativasWriter"),
        ("Tenants.RevocarAsignacionOperadorDelegadoCommandHandler", "IAsignacionesOperativasWriter"),

        // ── F3b: lectores de categoría B redirigidos de Clientes a Empresas ─
        //
        // Cada uno de estos handlers leía un ClienteId ya conocido (de un
        // Centro/Documento/Proyecto/Reclamación/Conversación/etc. ya cargado)
        // contra IClientesQueryContext — la tabla legacy Clientes. Desde la
        // congelación de Cliente (D2), esos Ids solo existen en Empresas para
        // cualquier fila creada después del corte, así que la lectura tenía
        // que repuntar también. Cruce de feature deliberado, mismo motivo que
        // el bloque de escritura de más arriba: Cliente y Empresa comparten
        // agregado físico hasta F4.
        ("Asignaciones.ObtenerAsignacionesQueryHandler", "IEmpresasQueryContext"),

        // F4-P0 (2026-08-27): la última de las 6 consultas semánticas que D2
        // había dejado congeladas — la propia lista de /clientes. Sin
        // escrituras a la tabla legacy Clientes desde F3b, cualquier Cliente
        // dado de alta después del freeze era invisible en su propio
        // listado: problema de producto visible, no incertidumbre
        // arquitectónica, así que se repunta ahora sin esperar a F4.2b.
        // Discrimina Cliente de Empresa propia/Subcontrata con
        // EsCritico != null (mismo patrón que ObtenerSubcontratasQueryHandler
        // usa NivelServicio != null).
        ("Clientes.ObtenerClientesQueryHandler", "IEmpresasQueryContext"),

        // Este NO es un lector de categoría B (Id ya conocido) — es una de
        // las 6 consultas semánticas que D2 dejó congeladas, adelantada
        // deliberadamente antes de F4 tras una revisión adversaria (E2E real
        // en rojo: el asistente de alta guiada crea un Cliente y lo vincula
        // en la misma sesión vía este selector; congelado, el selector nunca
        // lo encontraba). Las otras 5 consultas de D2 §3 siguen intactas —
        // ver Project-Hydra-Negocio/tecnico/f3b-selectores-adelantados-2026-08-26.md.
        ("Clientes.ObtenerClientesParaSelectorQueryHandler", "IEmpresasQueryContext"),
        ("Clientes.ObtenerClientePorIdQueryHandler", "IEmpresasQueryContext"),
        ("Clientes.ObtenerResumenClienteQueryHandler", "IEmpresasQueryContext"),
        ("Comunicaciones.ObtenerConversacionesQueryHandler", "IEmpresasQueryContext"),
        ("Comunicaciones.ObtenerMacrosQueryHandler", "IEmpresasQueryContext"),
        ("Comunicaciones.ObtenerSugerenciasVisitaCorreoPendientesQueryHandler", "IEmpresasQueryContext"),
        ("Dashboard.ObtenerKpisBpoQueryHandler", "IEmpresasQueryContext"),
        ("Facturacion.CrearTarifaClienteCommandHandler", "IEmpresasQueryContext"),
        ("Facturacion.ObtenerResumenFacturacionQueryHandler", "IEmpresasQueryContext"),
        ("Facturacion.ObtenerTarifasClienteQueryHandler", "IEmpresasQueryContext"),
        ("Integraciones.ObtenerConexionesIntegracionQueryHandler", "IEmpresasQueryContext"),
        ("Integraciones.ObtenerLineasWhatsAppQueryHandler", "IEmpresasQueryContext"),
        ("Proyectos.ObtenerProyectoPorIdQueryHandler", "IEmpresasQueryContext"),
        ("Proyectos.ObtenerProyectosParaSelectorQueryHandler", "IEmpresasQueryContext"),
        // El listado no obliga a elegir Cliente empresarial: cada fila dice el suyo (razón social). El
        // join es interno: el Proyecto cuyo Cliente empresarial está dado de baja no se lista. El detalle
        // (ObtenerProyectoPorIdQueryHandler) no hace lo mismo: lee la razón social con FirstAsync y lanza.
        ("Proyectos.ObtenerProyectosQueryHandler", "IEmpresasQueryContext"),
        ("Reclamaciones.EnviarReclamacionCommandHandler", "IEmpresasQueryContext"),
        ("Reclamaciones.EnviarReclamacionEmpresaCommandHandler", "IEmpresasQueryContext"),
        ("Reclamaciones.ObtenerLoteReclamacionEmpresaQueryHandler", "IEmpresasQueryContext"),
        ("Reclamaciones.ObtenerLoteReclamacionQueryHandler", "IEmpresasQueryContext"),
        ("Reclamaciones.ObtenerReclamacionesEnviadasQueryHandler", "IEmpresasQueryContext"),
        ("Reclamaciones.ObtenerReclamacionesSinRespuestaQueryHandler", "IEmpresasQueryContext"),
        ("Reportes.GenerarInformeAsignacionesQueryHandler", "IEmpresasQueryContext"),
        ("Subcontratas.ObtenerCentrosConActividadDeSubcontrataQueryHandler", "IEmpresasQueryContext"),
        ("Subcontratas.ObtenerSupervisionSubcontrataQueryHandler", "IEmpresasQueryContext"),
        ("TiposDocumento.ActualizarLecturaIaClienteCommandHandler", "IEmpresasQueryContext"),
        ("TiposDocumento.EstablecerToleranciaClienteEmpresarialCommandHandler", "IEmpresasQueryContext"),
        ("Trabajadores.ObtenerDocumentacionPorCentroDeTrabajadorQueryHandler", "IEmpresasQueryContext"),
        ("Trabajadores.ResolverDeteccionAusenteCommandHandler", "IAsignacionRepository"),
        ("Visitas.ObtenerVisitasParaCalendarioQueryHandler", "IEmpresasQueryContext"),

        // Solicitud de incorporación a cartera (2026-09-22): el Coordinador CAE
        // y el Gestor CAE ven el Tenant propietario rotulado «Empresa» por su
        // nombre (ITenantsQueryContext), y la resolución avisa al Gestor CAE
        // con la misma NotificacionUsuario que ya usa ReasignarEjecutivoCliente.
        ("Operaciones.AceptarSolicitudIncorporacionCarteraCommandHandler", "INotificacionUsuarioRepository"),
        ("Operaciones.AceptarSolicitudIncorporacionCarteraCommandHandler", "ITenantsQueryContext"),
        ("Operaciones.ObtenerSolicitudesIncorporacionCarteraQueryHandler", "ITenantsQueryContext"),
        ("Operaciones.RechazarSolicitudIncorporacionCarteraCommandHandler", "INotificacionUsuarioRepository"),
        ("Operaciones.RechazarSolicitudIncorporacionCarteraCommandHandler", "ITenantsQueryContext"),
        ("Operaciones.RevocarIncorporacionCarteraCommandHandler", "INotificacionUsuarioRepository"),
        ("Operaciones.RevocarIncorporacionCarteraCommandHandler", "ITenantsQueryContext"),

        // Propuesta de apoyo (2026-10-08): el destinatario y quien la propone ven
        // el Tenant propietario rotulado «Empresa» por su nombre, igual que en la
        // solicitud de incorporación. Solo lee el nombre de los Tenants de las
        // propuestas que el repositorio ya acotó al Operador CAE de origen.
        ("Operaciones.ObtenerPropuestasApoyoPendientesQueryHandler", "ITenantsQueryContext"),

        // Aviso de apoyo aceptado o terminado (2026-10-09, I4): el control del
        // Coordinador CAE sobre quién entra en un Tenant propietario es posterior, y
        // es este aviso. Como en la incorporación a cartera, es una notificación
        // sellada con el Tenant de origen del Operador CAE que nombra el Tenant
        // propietario por su nombre (solo lee el de la propuesta ya cargada).
        ("Operaciones.AceptarPropuestaApoyoCarteraCommandHandler", "INotificacionUsuarioRepository"),
        ("Operaciones.AceptarPropuestaApoyoCarteraCommandHandler", "ITenantsQueryContext"),
        ("Operaciones.TerminarApoyoCarteraCommandHandler", "INotificacionUsuarioRepository"),
        ("Operaciones.TerminarApoyoCarteraCommandHandler", "ITenantsQueryContext"),
    };

    [Fact]
    public void Ninguna_referencia_cruzada_de_persistencia_entre_features_nueva_sin_lista_blanca()
    {
        var application = typeof(ICommand).Assembly;

        var handlers = application.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false })
            .Where(t => t.GetInterfaces()
                .Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequestHandler<,>)));

        var infractores = new List<string>();

        foreach (var handler in handlers)
        {
            var featureHandler = Feature(handler.Namespace);
            if (featureHandler is null) continue; // fuera de src/CaeManager.Application/<Feature>/..., no aplica

            var dependenciasDePersistencia = handler.GetConstructors()
                .SelectMany(c => c.GetParameters())
                .Select(p => p.ParameterType)
                .Distinct()
                .Where(t => NombreInterfazDePersistencia.IsMatch(t.Name));

            foreach (var dependencia in dependenciasDePersistencia)
            {
                var featureDependencia = Feature(dependencia.Namespace);
                if (featureDependencia is null) continue; // Common/DependencyInjection: no es "otra feature"
                if (featureDependencia == featureHandler) continue; // dependencia dentro de su propia feature

                var referencia = ($"{featureHandler}.{handler.Name}", dependencia.Name);
                if (ReferenciasCruzadasPermitidas.Contains(referencia)) continue;

                infractores.Add($"(\"{referencia.Item1}\", \"{referencia.Item2}\")");
            }
        }

        string.Join(", ", infractores.Distinct().OrderBy(x => x)).Should().BeEmpty(
            "una referencia cruzada nueva entre features tiene que ser una decisión deliberada: si el handler " +
            "listado necesita de verdad la interfaz de la otra feature, añade la tupla a " +
            "ReferenciasCruzadasPermitidas en este mismo commit — si no la necesita, es la señal de que se " +
            "coló un acoplamiento que el revisor no pilló");
    }

    // "Feature" = primer segmento del namespace bajo CaeManager.Application
    // (lectura, I*QueryContext) o CaeManager.Domain (escritura, I*Repository),
    // saltando el segmento de módulo (Inbound, Outbound, Nucleo; ADR-013 § 4.7):
    // CaeManager.Application.Inbound.ContratosAcceso.X es la feature ContratosAcceso,
    // la misma que antes de M1, para que el movimiento no funda las features de un módulo.
    // Common/DependencyInjection son compartidos por diseño (p. ej. IUnitOfWork),
    // no pertenecen a ninguna feature y quedan fuera de esta comprobación.
    private static string? Feature(string? ns)
    {
        if (ns is null) return null;

        var segmentos = ns.Split('.');
        if (segmentos.Length < 3) return null;
        if (segmentos[0] != "CaeManager") return null;
        if (segmentos[1] != "Application" && segmentos[1] != "Domain") return null;

        var indice = segmentos[2] is "Inbound" or "Outbound" or "Nucleo" ? 3 : 2;
        if (segmentos.Length <= indice) return null;

        var feature = segmentos[indice];
        return feature is "Common" or "DependencyInjection" ? null : feature;
    }
}
