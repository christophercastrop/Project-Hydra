global using MarcaDeProcesamiento = CaeManager.Domain.BandejaSalida.ProcesamientoEventoBandejaSalida;
using EventoTransaccional = CaeManager.Domain.BandejaSalida.EventoBandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using System.Reflection;
using CaeManager.Application.ApiKeys;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Blindaje42;
using CaeManager.Application.BusquedaGlobal;
using CaeManager.Application.Centros;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.Empresas;
using CaeManager.Application.Facturacion;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Incidencias;
using CaeManager.Application.Importacion;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Notificaciones;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Reportes;
using CaeManager.Application.Retencion;
using CaeManager.Application.Subcontratas;
using CaeManager.Application.Telemetria;
using CaeManager.Application.Tenants;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Vehiculos;
using CaeManager.Application.Visitas;
using CaeManager.Domain.ApiKeys;
using CaeManager.Domain.AsistenteIa;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Blindaje42;
using CaeManager.Domain.BusquedaGlobal;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Cumplimiento;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Facturacion;
using CaeManager.Domain.Gestiones;
using CaeManager.Domain.Importacion;
using CaeManager.Domain.Incidencias;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Reclamaciones;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Reportes;
using CaeManager.Domain.Subcontratas;
using CaeManager.Domain.Telemetria;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Vehiculos;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Persistence.Seed;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace CaeManager.Infrastructure.Persistence;

public partial class CaeManagerDbContext(
    DbContextOptions<CaeManagerDbContext> options,
    IDataProtectionProvider dataProtectionProvider,
    ITenantActual tenantActual)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options), IUnitOfWork,
        IEmpresasQueryContext, ISubcontratasQueryContext, ICentrosQueryContext,
        ITrabajadoresQueryContext, ITiposDocumentoQueryContext, IDocumentosQueryContext, IDocumentosIaQueryContext,
        INotificacionesQueryContext, IAsignacionesQueryContext, IVisitasQueryContext, IVehiculosQueryContext,
        IConfiguracionQueryContext, IAuditoriaQueryContext, ITenantsQueryContext,
        IFacturacionQueryContext, IProyectosQueryContext, IRequisitosEventoQueryContext, IRetencionQueryContext,
        IIncidenciasQueryContext, IComunicacionesQueryContext, IApiKeysQueryContext, IIntegracionesQueryContext,
        IGestionesQueryContext, IProveedoresPlataformaCaeQueryContext, IReclamacionesQueryContext,
        ITelemetriaQueryContext, CaeManager.Application.Contactos.IContactosAgendaQueryContext,
        CaeManager.Application.Plantillas.IPlantillasQueryContext, IImportacionQueryContext, IReportesQueryContext,
        IOperacionesQueryContext, CaeManager.Application.Tenants.IEncargosAdministracionQueryContext,
        CaeManager.Application.Plataforma.IConcesionesAprovisionamientoQueryContext,
        CaeManager.Application.Inbound.ContratosAcceso.IContratosAccesoQueryContext,
        CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento.IEstadoCumplimientoInboundContext,
        CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento.IEstadoCumplimientoInboundQueryContext,
        CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.IEvidenciasInboundQueryContext,
        CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.IVeredictosInboundQueryContext,
        CaeManager.Application.Inbound.InformacionCentro.IInformacionCentroQueryContext,
        CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion.IPendientesValidacionInboundQueryContext,
        CaeManager.Application.Inbound.AutorizacionesLectura.IAutorizacionesLecturaQueryContext,
        CaeManager.Application.Inbound.ConsentimientoLectura.IConsentimientoLecturaQueryContext,
        CaeManager.Application.Inbound.AccesoFisico.Bitacora.IBitacoraAccesoQueryContext,
        CaeManager.Application.Inbound.AccesoFisico.PlantillasCredencial.IPlantillaCredencialQueryContext,
        CaeManager.Application.Inbound.ConfiguracionTenant.IConfiguracionInboundQueryContext,
        IBlindaje42QueryContext,
        IBusquedaGlobalQueryContext,
        CaeManager.Application.VigilanciaNormativa.IVigilanciaNormativaQueryContext,
        CaeManager.Application.AsistenteIa.Tareas.ITareasAsistenteQueryContext,
        CaeManager.Application.EstadoMaterializado.IEstadoMaterializadoQueryContext,
        IRestauracionCambiosDeComando, IDescarteCambiosPendientes, CaeManager.Application.Dashboard.ICierresCuadroDireccion,
        CaeManager.Application.Dashboard.TarifasOperadorCae.ITarifasOperadorCaeContext,
        CaeManager.Application.Facturacion.LiquidacionesOperadorCae.ICobrosLiquidacionOperadorCaeContext,
        CaeManager.Application.Calendario.ICalendarioLaboralQueryContext,
        CaeManager.Application.Inbound.CatalogoBase.ICatalogoBaseQueryContext,
        CaeManager.Application.Inbound.Requisitos.IPlantillasRequisitosQueryContext,
        CaeManager.Application.Inbound.Comercial.ILineaInboundQueryContext,
        CaeManager.Application.Comercial.LineaOutbound.ILineaOutboundQueryContext
{
    // Línea Inbound vigente del Tenant beneficiario: el runtime solo tiene SELECT y la política aislamiento_tenant.
    IQueryable<CaeManager.Domain.Comercial.ProductoContratado> CaeManager.Application.Inbound.Comercial.ILineaInboundQueryContext.ProductosContratados => ProductosContratados.AsNoTracking();

    // Estado de la línea Outbound del Tenant beneficiario (guarda de EP-4): mismo SELECT y misma política.
    IQueryable<CaeManager.Domain.Comercial.ProductoContratado> CaeManager.Application.Comercial.LineaOutbound.ILineaOutboundQueryContext.ProductosContratados => ProductosContratados.AsNoTracking();

    // Plantillas de requisitos del Tenant TCE (B-14), con RLS por Tenant.
    public DbSet<CaeManager.Domain.Inbound.Requisitos.PlantillaRequisitos> PlantillasRequisitos => Set<CaeManager.Domain.Inbound.Requisitos.PlantillaRequisitos>();
    public DbSet<CaeManager.Domain.Inbound.FormulariosCentro.PublicacionFormularioCentro> PublicacionesFormularioCentro => Set<CaeManager.Domain.Inbound.FormulariosCentro.PublicacionFormularioCentro>();
    public DbSet<CaeManager.Domain.Inbound.Requisitos.RequisitoPlantilla> RequisitosPlantilla => Set<CaeManager.Domain.Inbound.Requisitos.RequisitoPlantilla>();
    public DbSet<CaeManager.Domain.Inbound.Requisitos.ExcepcionRequisito> ExcepcionesRequisito => Set<CaeManager.Domain.Inbound.Requisitos.ExcepcionRequisito>();
    public DbSet<CaeManager.Domain.Inbound.Requisitos.EquivalenciaDocumental> EquivalenciasDocumentales => Set<CaeManager.Domain.Inbound.Requisitos.EquivalenciaDocumental>();
    IQueryable<CaeManager.Domain.Inbound.Requisitos.PlantillaRequisitos> CaeManager.Application.Inbound.Requisitos.IPlantillasRequisitosQueryContext.PlantillasRequisitos => PlantillasRequisitos.AsNoTracking();
    IQueryable<CaeManager.Domain.Inbound.Requisitos.RequisitoPlantilla> CaeManager.Application.Inbound.Requisitos.IPlantillasRequisitosQueryContext.RequisitosPlantilla => RequisitosPlantilla.AsNoTracking();
    IQueryable<CaeManager.Domain.Inbound.Requisitos.ExcepcionRequisito> CaeManager.Application.Inbound.Requisitos.IPlantillasRequisitosQueryContext.ExcepcionesRequisito => ExcepcionesRequisito.AsNoTracking();
    IQueryable<CaeManager.Domain.Inbound.Requisitos.EquivalenciaDocumental> CaeManager.Application.Inbound.Requisitos.IPlantillasRequisitosQueryContext.EquivalenciasDocumentales => EquivalenciasDocumentales.AsNoTracking();
    IQueryable<Guid> CaeManager.Application.Inbound.Requisitos.IPlantillasRequisitosQueryContext.TiposDocumentoArchivadosIds =>
        TiposDocumento.Where(t => t.Archivado).Select(t => t.Id);

    // Capas del contrato de acceso (B-15-esquema), del Tenant TCE con RLS por Tenant: Actividades y riesgos del contrato y
    // ajustes por contrato y requisito. Los lee la resolución por capas de la aptitud Inbound (B-15b).
    public DbSet<CaeManager.Domain.Inbound.ContratosAcceso.ActividadContrato> ActividadesContrato => Set<CaeManager.Domain.Inbound.ContratosAcceso.ActividadContrato>();
    public DbSet<CaeManager.Domain.Inbound.ContratosAcceso.RiesgoContrato> RiesgosContrato => Set<CaeManager.Domain.Inbound.ContratosAcceso.RiesgoContrato>();
    public DbSet<CaeManager.Domain.Inbound.Requisitos.AjusteRequisitoContrato> AjustesRequisitoContrato => Set<CaeManager.Domain.Inbound.Requisitos.AjusteRequisitoContrato>();
    IQueryable<CaeManager.Domain.Inbound.ContratosAcceso.ActividadContrato> CaeManager.Application.Inbound.ContratosAcceso.IContratosAccesoQueryContext.ActividadesContrato => ActividadesContrato.AsNoTracking();
    IQueryable<CaeManager.Domain.Inbound.ContratosAcceso.RiesgoContrato> CaeManager.Application.Inbound.ContratosAcceso.IContratosAccesoQueryContext.RiesgosContrato => RiesgosContrato.AsNoTracking();
    bool CaeManager.Application.Inbound.ContratosAcceso.IContratosAccesoQueryContext.HayTransaccionAbierta =>
        Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null;

    Task<T> CaeManager.Application.Inbound.ContratosAcceso.IContratosAccesoQueryContext.EnInstantaneaDeLecturaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken) =>
        InstantaneaDeLectura.EjecutarEstrictaAsync(this, lectura, cancellationToken);
    IQueryable<CaeManager.Domain.Inbound.Requisitos.AjusteRequisitoContrato> CaeManager.Application.Inbound.Requisitos.IPlantillasRequisitosQueryContext.AjustesRequisitoContrato => AjustesRequisitoContrato.AsNoTracking();
    IQueryable<CaeManager.Domain.Inbound.EvidenciasInbound.RevalidacionRequisitoInbound> CaeManager.Application.Inbound.Requisitos.IPlantillasRequisitosQueryContext.RevalidacionesRequisito =>
        Set<CaeManager.Domain.Inbound.EvidenciasInbound.RevalidacionRequisitoInbound>().AsNoTracking();
    IQueryable<CaeManager.Application.Inbound.Requisitos.ValidacionMaterializadaInbound>
        CaeManager.Application.Inbound.Requisitos.IPlantillasRequisitosQueryContext.ValidacionesMaterializadas(
            Guid[] contratos, Guid[]? evidencias) =>
        CaeManager.Application.Inbound.Requisitos.ValidacionMaterializadaInbound.De(VeredictosInbound.AsNoTracking(), contratos, evidencias);

    // Catálogo base de Plataforma (B-13): global, sin Tenant ni RLS; el runtime solo tiene SELECT.
    public DbSet<CaeManager.Domain.Inbound.CatalogoBase.ActividadCatalogo> CatalogoActividades => Set<CaeManager.Domain.Inbound.CatalogoBase.ActividadCatalogo>();
    public DbSet<CaeManager.Domain.Inbound.CatalogoBase.CodigoOficialActividad> CatalogoActividadesCodigosOficiales => Set<CaeManager.Domain.Inbound.CatalogoBase.CodigoOficialActividad>();
    public DbSet<CaeManager.Domain.Inbound.CatalogoBase.RiesgoCatalogo> CatalogoRiesgos => Set<CaeManager.Domain.Inbound.CatalogoBase.RiesgoCatalogo>();
    public DbSet<CaeManager.Domain.Inbound.CatalogoBase.RequisitoBase> CatalogoRequisitosBase => Set<CaeManager.Domain.Inbound.CatalogoBase.RequisitoBase>();
    public DbSet<CaeManager.Domain.Inbound.CatalogoBase.ReglaRiesgoRequisito> CatalogoReglasRiesgoRequisito => Set<CaeManager.Domain.Inbound.CatalogoBase.ReglaRiesgoRequisito>();
    public DbSet<CaeManager.Domain.Inbound.CatalogoBase.PuestoCatalogo> CatalogoPuestos => Set<CaeManager.Domain.Inbound.CatalogoBase.PuestoCatalogo>();
    public DbSet<CaeManager.Domain.Inbound.CatalogoBase.ReglaPuestoRequisito> CatalogoReglasPuestoRequisito => Set<CaeManager.Domain.Inbound.CatalogoBase.ReglaPuestoRequisito>();
    IQueryable<CaeManager.Domain.Inbound.CatalogoBase.ActividadCatalogo> CaeManager.Application.Inbound.CatalogoBase.ICatalogoBaseQueryContext.CatalogoActividades => CatalogoActividades.AsNoTracking();
    IQueryable<CaeManager.Domain.Inbound.CatalogoBase.CodigoOficialActividad> CaeManager.Application.Inbound.CatalogoBase.ICatalogoBaseQueryContext.CatalogoActividadesCodigosOficiales => CatalogoActividadesCodigosOficiales.AsNoTracking();
    IQueryable<CaeManager.Domain.Inbound.CatalogoBase.RiesgoCatalogo> CaeManager.Application.Inbound.CatalogoBase.ICatalogoBaseQueryContext.CatalogoRiesgos => CatalogoRiesgos.AsNoTracking();
    IQueryable<CaeManager.Domain.Inbound.CatalogoBase.RequisitoBase> CaeManager.Application.Inbound.CatalogoBase.ICatalogoBaseQueryContext.CatalogoRequisitosBase => CatalogoRequisitosBase.AsNoTracking();
    IQueryable<CaeManager.Domain.Inbound.CatalogoBase.ReglaRiesgoRequisito> CaeManager.Application.Inbound.CatalogoBase.ICatalogoBaseQueryContext.CatalogoReglasRiesgoRequisito => CatalogoReglasRiesgoRequisito.AsNoTracking();
    IQueryable<CaeManager.Domain.Inbound.CatalogoBase.PuestoCatalogo> CaeManager.Application.Inbound.CatalogoBase.ICatalogoBaseQueryContext.CatalogoPuestos => CatalogoPuestos.AsNoTracking();
    IQueryable<CaeManager.Domain.Inbound.CatalogoBase.ReglaPuestoRequisito> CaeManager.Application.Inbound.CatalogoBase.ICatalogoBaseQueryContext.CatalogoReglasPuestoRequisito => CatalogoReglasPuestoRequisito.AsNoTracking();

    public DbSet<CaeManager.Domain.CalendarioLaboral.FestivoOficial> FestivosOficiales => Set<CaeManager.Domain.CalendarioLaboral.FestivoOficial>();
    IQueryable<CaeManager.Domain.CalendarioLaboral.FestivoOficial> CaeManager.Application.Calendario.ICalendarioLaboralQueryContext.FestivosOficiales => FestivosOficiales.AsNoTracking();
    public DbSet<CaeManager.Domain.CalendarioLaboral.CalendarioLaboralPersona> CalendariosLaboralesPersona => Set<CaeManager.Domain.CalendarioLaboral.CalendarioLaboralPersona>();
    IQueryable<CaeManager.Domain.CalendarioLaboral.CalendarioLaboralPersona> CaeManager.Application.Calendario.ICalendarioLaboralQueryContext.CalendariosLaboralesPersona => CalendariosLaboralesPersona.AsNoTracking();

    public DbSet<CaeManager.Domain.Dashboard.TarifaOperadorCae> TarifasOperadorCae => Set<CaeManager.Domain.Dashboard.TarifaOperadorCae>();
    IQueryable<CaeManager.Domain.Dashboard.TarifaOperadorCae> CaeManager.Application.Dashboard.TarifasOperadorCae.ITarifasOperadorCaeContext.TarifasOperadorCae => TarifasOperadorCae;
    void CaeManager.Application.Dashboard.TarifasOperadorCae.ITarifasOperadorCaeContext.Agregar(CaeManager.Domain.Dashboard.TarifaOperadorCae tarifa) => TarifasOperadorCae.Add(tarifa);
    public DbSet<CaeManager.Domain.Facturacion.CobroLiquidacionOperadorCae> CobrosLiquidacionOperadorCae => Set<CaeManager.Domain.Facturacion.CobroLiquidacionOperadorCae>();
    IQueryable<CaeManager.Domain.Facturacion.CobroLiquidacionOperadorCae> CaeManager.Application.Facturacion.LiquidacionesOperadorCae.ICobrosLiquidacionOperadorCaeContext.CobrosLiquidacionOperadorCae => CobrosLiquidacionOperadorCae;
    void CaeManager.Application.Facturacion.LiquidacionesOperadorCae.ICobrosLiquidacionOperadorCaeContext.Agregar(CaeManager.Domain.Facturacion.CobroLiquidacionOperadorCae cobro) => CobrosLiquidacionOperadorCae.Add(cobro);
    Task<CaeManager.Domain.Facturacion.CobroLiquidacionOperadorCae?> CaeManager.Application.Facturacion.LiquidacionesOperadorCae.ICobrosLiquidacionOperadorCaeContext.ObtenerActualAsync(IQueryable<CaeManager.Domain.Facturacion.CobroLiquidacionOperadorCae> consulta, CancellationToken cancellationToken) => this.ObtenerActualAsync(consulta, cancellationToken);
    public DbSet<CaeManager.Domain.Dashboard.CierreMensualTenantBeneficiario> CierresMensualesTenantBeneficiario => Set<CaeManager.Domain.Dashboard.CierreMensualTenantBeneficiario>();
    IQueryable<CaeManager.Domain.Dashboard.CierreMensualTenantBeneficiario> CaeManager.Application.Dashboard.ICierresCuadroDireccion.CierresMensuales => CierresMensualesTenantBeneficiario;
    void CaeManager.Application.Dashboard.ICierresCuadroDireccion.Agregar(CaeManager.Domain.Dashboard.CierreMensualTenantBeneficiario cierre) => CierresMensualesTenantBeneficiario.Add(cierre);

    IInstantaneaCambiosDeComando IRestauracionCambiosDeComando.CapturarRestauracion() => ConcurrenciaContexto.CapturarRestauracion(this);

    void IDescarteCambiosPendientes.DescartarCambiosPendientes() => ChangeTracker.Clear();

    private readonly IDataProtector _protectorReclamacion =
        dataProtectionProvider.CreateProtector("CaeManager.EnvioReclamacion.ContenidoInicial.v1");

    private readonly IDataProtector _protectorCredenciales =
        dataProtectionProvider.CreateProtector("CaeManager.PlataformaAcceso.Credenciales.v1"); // nombre de protector sin cambiar: renombrar rompería el descifrado de filas ya cifradas.
    private readonly IDataProtector _protectorCredencialesEmpresa =
        dataProtectionProvider.CreateProtector("CaeManager.CredencialAccesoEmpresa.Credenciales.v1");
    private readonly IDataProtector _protectorCredencialesSubcontrata =
        dataProtectionProvider.CreateProtector("CaeManager.CredencialAccesoSubcontrata.Credenciales.v1");
    // Protector propio para los accesos de cada Empresa a la Plataforma CAE de un Cliente
    // empresarial (caja «Plataforma CAE» de Cliente 360): un compromiso de otro protector de
    // credenciales no abre estos, y viceversa.
    private readonly IDataProtector _protectorAccesosPlataformaCae =
        dataProtectionProvider.CreateProtector("CaeManager.AccesoPlataformaCaeEmpresa.Credenciales.v1");
    private readonly IDataProtector _protectorCredencialesIntegracion =
        dataProtectionProvider.CreateProtector("CaeManager.CredencialIntegracion.Credenciales.v1");
    private readonly IDataProtector _protectorCredencialesConexionPlataformaCae =
        dataProtectionProvider.CreateProtector("CaeManager.CredencialConexionPlataformaCae.Credenciales.v1");
    // Protector propio, separado del de credenciales (auditoría módulo 6):
    // el payload crudo de un webhook es PHI/PII de conversación (cuerpos,
    // teléfonos, nombres), no un secreto de autenticación — un compromiso de
    // uno de los dos protectores no debe exponer automáticamente el otro.
    private readonly IDataProtector _protectorPayloadWebhook =
        dataProtectionProvider.CreateProtector("CaeManager.EventoWebhook.PayloadCrudo.v1");

    // Cacheados una vez por tipo: MakeGenericMethod en cada entidad del
    // bucle de OnModelCreating es barato, pero GetMethod (búsqueda por
    // nombre) no hace falta repetirlo en cada arranque del modelo.
    private static readonly MethodInfo MetodoAplicarFiltroTenant =
        typeof(CaeManagerDbContext).GetMethod(nameof(AplicarFiltroTenant), BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo MetodoAplicarFiltroTenantConSoftDelete =
        typeof(CaeManagerDbContext).GetMethod(nameof(AplicarFiltroTenantConSoftDelete), BindingFlags.NonPublic | BindingFlags.Instance)!;

    // Lambdas C# reales (no Expression.Constant manual) — ver el comentario
    // en OnModelCreating sobre por qué esto es lo que hace que el filtro se
    // revincule contra el DbContext real de cada request en vez de quedar
    // congelado en el modelo cacheado.
    private void AplicarFiltroTenant<TEntidad>(ModelBuilder builder) where TEntidad : EntidadConTenant =>
        builder.Entity<TEntidad>().HasQueryFilter(e => e.TenantId == tenantActual.TenantId);

    private void AplicarFiltroTenantConSoftDelete<TEntidad>(ModelBuilder builder) where TEntidad : EntidadBase =>
        builder.Entity<TEntidad>().HasQueryFilter(e => !e.EstaEliminado && e.TenantId == tenantActual.TenantId);

    /// <summary>Mismo criterio de compatibilidad legada que DiskFileStorageService.AbrirAsync: un valor que no descifra con el protector actual es un payload guardado en claro antes de que existiera este cifrado.</summary>
    private string DescifrarPayloadWebhookConCompatibilidadLegado(string valorCifrado)
    {
        try
        {
            return _protectorPayloadWebhook.Unprotect(valorCifrado);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return valorCifrado;
        }
    }

    public DbSet<Centro> Centros => Set<Centro>();
    IQueryable<Centro> ICentrosQueryContext.Centros => Centros;
    public DbSet<CanalGestionDocumental> CanalesGestionDocumental => Set<CanalGestionDocumental>();
    IQueryable<CanalGestionDocumental> ICentrosQueryContext.CanalesGestionDocumental => CanalesGestionDocumental;
    public DbSet<CentroAlias> CentrosAlias => Set<CentroAlias>();
    IQueryable<CentroAlias> ICentrosQueryContext.CentrosAlias => CentrosAlias;
    public DbSet<Empresa> Empresas => Set<Empresa>();
    IQueryable<Empresa> IEmpresasQueryContext.Empresas => Empresas;
    public DbSet<CredencialAccesoEmpresa> CredencialesAccesoEmpresa => Set<CredencialAccesoEmpresa>();
    public DbSet<DelegacionEmpresa> DelegacionesEmpresa => Set<DelegacionEmpresa>();
    public DbSet<OficioEmpresa> OficiosEmpresa => Set<OficioEmpresa>();
    IQueryable<CredencialAccesoEmpresa> IEmpresasQueryContext.CredencialesAccesoEmpresa => CredencialesAccesoEmpresa;
    public DbSet<PlataformaCaeClienteEmpresarial> PlataformasCaeClienteEmpresarial => Set<PlataformaCaeClienteEmpresarial>();
    IQueryable<PlataformaCaeClienteEmpresarial> IEmpresasQueryContext.PlataformasCaeClienteEmpresarial => PlataformasCaeClienteEmpresarial;
    public DbSet<AccesoPlataformaCaeEmpresa> AccesosPlataformaCaeEmpresa => Set<AccesoPlataformaCaeEmpresa>();
    IQueryable<AccesoPlataformaCaeEmpresa> IEmpresasQueryContext.AccesosPlataformaCaeEmpresa => AccesosPlataformaCaeEmpresa;
    IQueryable<DelegacionEmpresa> IEmpresasQueryContext.DelegacionesEmpresa => DelegacionesEmpresa;
    IQueryable<OficioEmpresa> IEmpresasQueryContext.OficiosEmpresa => OficiosEmpresa;
    public DbSet<CredencialAccesoSubcontrata> CredencialesAccesoSubcontrata => Set<CredencialAccesoSubcontrata>();
    IQueryable<CredencialAccesoSubcontrata> ISubcontratasQueryContext.CredencialesAccesoSubcontrata => CredencialesAccesoSubcontrata;
    public DbSet<VerificacionExternaSubcontrata> VerificacionesExternaSubcontrata => Set<VerificacionExternaSubcontrata>();
    IQueryable<VerificacionExternaSubcontrata> ISubcontratasQueryContext.VerificacionesExternaSubcontrata => VerificacionesExternaSubcontrata;
    public DbSet<RelacionEmpresarial> RelacionesEmpresariales => Set<RelacionEmpresarial>();
    IQueryable<RelacionEmpresarial> IEmpresasQueryContext.RelacionesEmpresariales => RelacionesEmpresariales;
    public DbSet<SolicitudCertificacionTgss> SolicitudesCertificacionTgss => Set<SolicitudCertificacionTgss>();
    IQueryable<SolicitudCertificacionTgss> IBlindaje42QueryContext.SolicitudesCertificacionTgss => SolicitudesCertificacionTgss;
    public DbSet<Trabajador> Trabajadores => Set<Trabajador>();
    IQueryable<Trabajador> ITrabajadoresQueryContext.Trabajadores => Trabajadores;
    public DbSet<DeteccionTrabajador> DeteccionesTrabajador => Set<DeteccionTrabajador>();
    IQueryable<DeteccionTrabajador> ITrabajadoresQueryContext.DeteccionesTrabajador => DeteccionesDeDocumentosOperativos;
    internal IQueryable<DeteccionTrabajador> DeteccionesDeDocumentosOperativos =>
        from deteccion in DeteccionesTrabajador
        join documento in Documentos.OperativosConEspecificos(incluirlos: true) on deteccion.DocumentoId equals documento.Id
        where documento.EmpresaId == deteccion.EmpresaId
        select deteccion;
    public DbSet<TipoDocumento> TiposDocumento => Set<TipoDocumento>();
    IQueryable<TipoDocumento> ITiposDocumentoQueryContext.TiposDocumento => TiposDocumento;
    public DbSet<TipoDocumentoCentro> TiposDocumentoCentros => Set<TipoDocumentoCentro>();
    IQueryable<TipoDocumentoCentro> ITiposDocumentoQueryContext.TiposDocumentoCentros => TiposDocumentoCentros;
    public DbSet<TipoDocumentoAlias> TiposDocumentoAlias => Set<TipoDocumentoAlias>();
    IQueryable<TipoDocumentoAlias> ITiposDocumentoQueryContext.TiposDocumentoAlias => TiposDocumentoAlias;
    public DbSet<ConfiguracionIaDocumentoCliente> ConfiguracionesIaDocumentoCliente => Set<ConfiguracionIaDocumentoCliente>();
    IQueryable<ConfiguracionIaDocumentoCliente> ITiposDocumentoQueryContext.ConfiguracionesIaDocumentoCliente => ConfiguracionesIaDocumentoCliente;
    public DbSet<ToleranciaDocumentoClienteEmpresarial> ToleranciasDocumentoClienteEmpresarial => Set<ToleranciaDocumentoClienteEmpresarial>();
    IQueryable<ToleranciaDocumentoClienteEmpresarial> ITiposDocumentoQueryContext.ToleranciasDocumentoClienteEmpresarial => ToleranciasDocumentoClienteEmpresarial;
    public DbSet<RevisionIaDocumento> RevisionesIaDocumento => Set<RevisionIaDocumento>();
    IQueryable<RevisionIaDocumento> IDocumentosQueryContext.RevisionesIaDocumento => RevisionesIaDocumento;
    public DbSet<AprobacionDocumento> AprobacionesDocumento => Set<AprobacionDocumento>();
    IQueryable<AprobacionDocumento> IDocumentosQueryContext.AprobacionesDocumento => AprobacionesDocumento;
    public DbSet<ExtraccionIaCache> ExtraccionesIaCache => Set<ExtraccionIaCache>();
    IQueryable<ExtraccionIaCache> IDocumentosIaQueryContext.ExtraccionesIaCache => ExtraccionesIaCache;
    public DbSet<AuditoriaExtraccionIa> AuditoriasExtraccionIa => Set<AuditoriaExtraccionIa>();
    IQueryable<AuditoriaExtraccionIa> IDocumentosIaQueryContext.AuditoriasExtraccionIa => AuditoriasExtraccionIa;
    public DbSet<ExtraccionIaCacheDocumento> ExtraccionesIaCacheDocumentos => Set<ExtraccionIaCacheDocumento>();
    public DbSet<TrabajoAnalisisDocumento> TrabajosAnalisisDocumento => Set<TrabajoAnalisisDocumento>();
    public DbSet<CaeManager.Domain.Exportacion.SolicitudExportacionCompleta> SolicitudesExportacionCompleta =>
        Set<CaeManager.Domain.Exportacion.SolicitudExportacionCompleta>();
    public DbSet<FirmaDigitalDocumento> FirmasDigitalesDocumento => Set<FirmaDigitalDocumento>();
    IQueryable<FirmaDigitalDocumento> IDocumentosQueryContext.FirmasDigitalesDocumento => FirmasDigitalesDocumento;
    public DbSet<FirmaEnCampoDocumento> FirmasEnCampoDocumento => Set<FirmaEnCampoDocumento>();
    IQueryable<FirmaEnCampoDocumento> IDocumentosQueryContext.FirmasEnCampoDocumento => FirmasEnCampoDocumento;
    public DbSet<FirmaGuardadaUsuario> FirmasGuardadasUsuario => Set<FirmaGuardadaUsuario>();
    IQueryable<FirmaGuardadaUsuario> IDocumentosQueryContext.FirmasGuardadasUsuario => FirmasGuardadasUsuario;
    public DbSet<SelloEmpresa> SellosEmpresa => Set<SelloEmpresa>();
    IQueryable<SelloEmpresa> IDocumentosQueryContext.SellosEmpresa => SellosEmpresa;
    public DbSet<VerificacionDocumentoOficial> VerificacionesDocumentoOficial => Set<VerificacionDocumentoOficial>();
    IQueryable<VerificacionDocumentoOficial> IDocumentosQueryContext.VerificacionesDocumentoOficial => VerificacionesDocumentoOficial;
    public DbSet<AcreditacionDocumentoPlataforma> AcreditacionesDocumentoPlataforma => Set<AcreditacionDocumentoPlataforma>();
    IQueryable<AcreditacionDocumentoPlataforma> IDocumentosQueryContext.AcreditacionesDocumentoPlataforma => AcreditacionesDocumentoPlataforma;
    public DbSet<RechazoAcreditacionDocumentoPlataforma> RechazosAcreditacionDocumentoPlataforma => Set<RechazoAcreditacionDocumentoPlataforma>();
    IQueryable<RechazoAcreditacionDocumentoPlataforma> IDocumentosQueryContext.RechazosAcreditacionDocumentoPlataforma => RechazosAcreditacionDocumentoPlataforma;
    public DbSet<CambioEstadoAcreditacionPlataforma> CambiosEstadoAcreditacionPlataforma => Set<CambioEstadoAcreditacionPlataforma>();
    IQueryable<CambioEstadoAcreditacionPlataforma> IDocumentosQueryContext.CambiosEstadoAcreditacionPlataforma => CambiosEstadoAcreditacionPlataforma;
    public DbSet<NotificacionUsuario> NotificacionesUsuario => Set<NotificacionUsuario>();
    IQueryable<NotificacionUsuario> INotificacionesQueryContext.NotificacionesUsuario => NotificacionesUsuario;
    public DbSet<Documento> Documentos => Set<Documento>();
    public DbSet<CaeManager.Domain.Archivos.ArchivoPendienteDeReferencia> ArchivosPendientesDeReferencia => Set<CaeManager.Domain.Archivos.ArchivoPendienteDeReferencia>();
    IQueryable<Documento> IDocumentosQueryContext.Documentos => Documentos;
    Task<bool> IDocumentosQueryContext.ExisteDocumentoReservadoAsync(Guid id, CancellationToken cancellationToken) =>
        TenantPropietarioId is null
            ? throw new InvalidOperationException("No se puede comprobar la subida sin el Tenant propietario.")
            : new Repositories.DocumentoRepository(this).PodriaExistirAsync(id, cancellationToken);
    public DbSet<Asignacion> Asignaciones => Set<Asignacion>();
    IQueryable<Asignacion> IAsignacionesQueryContext.Asignaciones => Asignaciones;
    public DbSet<Visita> Visitas => Set<Visita>();
    IQueryable<Visita> IVisitasQueryContext.Visitas => Visitas;
    public DbSet<VisitaTrabajador> VisitasTrabajadores => Set<VisitaTrabajador>();
    IQueryable<VisitaTrabajador> IVisitasQueryContext.VisitasTrabajadores => VisitasTrabajadores;
    public DbSet<Vehiculo> Vehiculos => Set<Vehiculo>();
    IQueryable<Vehiculo> IVehiculosQueryContext.Vehiculos => Vehiculos;
    public DbSet<ParametroSistema> ParametrosSistema => Set<ParametroSistema>();
    // Sin seguimiento (MJ-05): el contexto de un circuito de Blazor vive todo el circuito, y con seguimiento EF devuelve
    // la instancia ya rastreada sin refrescar sus valores, de modo que un cambio de umbrales hecho por otro usuario
    // no se veía hasta recargar. Las escrituras pasan por IParametroSistemaRepository o por la función SQL de
    // AjusteSegundoFactorPorPlataforma, no por este contrato. Las lecturas de las Queries de Inicio y del marco y las de
    // CalculoEstadoCentroService (con todos sus consumidores) pasan por MemoParametrosSistema (Application): un cambio hecho
    // desde otro circuito se ve en ellas como mucho a los 10 s (MemoPorContexto.Caducidad), y uno del mismo circuito al
    // instante (el Command lo invalida). El recálculo del estado materializado lee también por el memo, pero lo descarta al
    // empezar cada conjunto, y TransaccionDeComando lo descarta en cada intento. Las demás lecturas siguen yendo a la base.
    IQueryable<ParametroSistema> IConfiguracionQueryContext.ParametrosSistema => ParametrosSistema.AsNoTracking();
    public DbSet<RegistroAuditoria> RegistrosAuditoria => Set<RegistroAuditoria>();
    IQueryable<RegistroAuditoria> IAuditoriaQueryContext.RegistrosAuditoria => RegistrosAuditoria;
    public DbSet<RegistroAccesoDocumentoSensible> RegistrosAccesoDocumentoSensible => Set<RegistroAccesoDocumentoSensible>();
    IQueryable<RegistroAccesoDocumentoSensible> IAuditoriaQueryContext.RegistrosAccesoDocumentoSensible => RegistrosAccesoDocumentoSensible;
    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<CaeManager.Domain.AltaAutonoma.SolicitudAlta> SolicitudesAlta => Set<CaeManager.Domain.AltaAutonoma.SolicitudAlta>();
    public DbSet<CifPropietarioTenant> CifsPropietarioTenant => Set<CifPropietarioTenant>();
    public DbSet<CaeManager.Domain.Comercial.ProductoContratado> ProductosContratados => Set<CaeManager.Domain.Comercial.ProductoContratado>();
    IQueryable<Tenant> ITenantsQueryContext.Tenants => Tenants;
    public DbSet<TarifaCliente> TarifasCliente => Set<TarifaCliente>();
    IQueryable<TarifaCliente> IFacturacionQueryContext.TarifasCliente => TarifasCliente;
    public DbSet<Proyecto> Proyectos => Set<Proyecto>();
    IQueryable<Proyecto> IProyectosQueryContext.Proyectos => Proyectos;
    public DbSet<ProyectoTecnico> ProyectosTecnicos => Set<ProyectoTecnico>();
    IQueryable<ProyectoTecnico> IProyectosQueryContext.ProyectosTecnicos => ProyectosTecnicos;
    public DbSet<ProyectoRequisito> ProyectosRequisitos => Set<ProyectoRequisito>();
    IQueryable<ProyectoRequisito> IRequisitosEventoQueryContext.ProyectosRequisitos => ProyectosRequisitos;
    public DbSet<CaeManager.Domain.Inbound.ContratosAcceso.ContratoAcceso> ContratosAcceso => Set<CaeManager.Domain.Inbound.ContratosAcceso.ContratoAcceso>();

    // La FK compuesta conserva la titularidad incluso tras la baja del último Centro de Trabajo.
    // La consulta del Núcleo solo necesita los identificadores, con el filtro del Tenant propietario.
    internal IQueryable<Guid> TitularesConContratoDeAcceso => ContratosAcceso.Select(c => c.ClienteEmpresarialId);
    public DbSet<CaeManager.Domain.Inbound.ContratosAcceso.InvitacionAltaTecInbound> InvitacionesAltaTecInbound => Set<CaeManager.Domain.Inbound.ContratosAcceso.InvitacionAltaTecInbound>();
    IQueryable<CaeManager.Domain.Inbound.ContratosAcceso.ContratoAcceso> CaeManager.Application.Inbound.ContratosAcceso.IContratosAccesoQueryContext.ContratosAcceso => ContratosAcceso;
    // El filtro global ya quita los eliminados y los de otro Tenant; la condición explícita no depende de él.
    IQueryable<Guid> CaeManager.Application.Inbound.ContratosAcceso.IContratosAccesoQueryContext.CentrosVigentes =>
        Centros.Where(c => !c.EstaEliminado).Select(c => c.Id);
    public DbSet<CaeManager.Domain.Inbound.ContratosAcceso.HistorialVigenciaContrato> HistorialVigenciaContratos => Set<CaeManager.Domain.Inbound.ContratosAcceso.HistorialVigenciaContrato>();
    public DbSet<CaeManager.Domain.Inbound.ContratosAcceso.ParticipacionContratoAcceso> ParticipacionesContratoAcceso => Set<CaeManager.Domain.Inbound.ContratosAcceso.ParticipacionContratoAcceso>();

    public DbSet<CaeManager.Domain.Inbound.Cumplimiento.EstadoCumplimientoInbound> EstadosCumplimientoInbound => Set<CaeManager.Domain.Inbound.Cumplimiento.EstadoCumplimientoInbound>();
    public DbSet<CaeManager.Domain.Inbound.Cumplimiento.CambioCumplimientoInbound> CambiosCumplimientoInbound => Set<CaeManager.Domain.Inbound.Cumplimiento.CambioCumplimientoInbound>();

    IQueryable<CaeManager.Domain.Inbound.Cumplimiento.EstadoCumplimientoInbound> CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento.IEstadoCumplimientoInboundQueryContext.EstadosCumplimientoInbound => EstadosCumplimientoInbound;
    IQueryable<CaeManager.Domain.Inbound.Cumplimiento.CambioCumplimientoInbound> CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento.IEstadoCumplimientoInboundQueryContext.CambiosCumplimientoInbound => CambiosCumplimientoInbound;
    void CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento.IEstadoCumplimientoInboundContext.Agregar(CaeManager.Domain.Inbound.Cumplimiento.EstadoCumplimientoInbound estado) => EstadosCumplimientoInbound.Add(estado);
    void CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento.IEstadoCumplimientoInboundContext.Agregar(CaeManager.Domain.Inbound.Cumplimiento.CambioCumplimientoInbound cambio) => CambiosCumplimientoInbound.Add(cambio);

    public DbSet<CaeManager.Domain.Inbound.Cumplimiento.VigenciaCumplimientoInbound> VigenciasCumplimientoInbound => Set<CaeManager.Domain.Inbound.Cumplimiento.VigenciaCumplimientoInbound>();
    IQueryable<CaeManager.Domain.Inbound.Cumplimiento.VigenciaCumplimientoInbound> CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento.IEstadoCumplimientoInboundQueryContext.VigenciasCumplimientoInbound => VigenciasCumplimientoInbound;
    void CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento.IEstadoCumplimientoInboundContext.Agregar(CaeManager.Domain.Inbound.Cumplimiento.VigenciaCumplimientoInbound vigencia) => VigenciasCumplimientoInbound.Add(vigencia);

    Task<T> CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento.IEstadoCumplimientoInboundQueryContext.EnLecturaConfirmadaAsync<T>(
        Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken) =>
        InstantaneaDeLectura.EjecutarConfirmadaAsync(this, lectura, cancellationToken);

    Task CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento.IEstadoCumplimientoInboundQueryContext.EsperarRecalculoAsync(Guid contratoId) =>
        BloquearCumplimientoAsync(contratoId, compartido: true);

    Task CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento.IEstadoCumplimientoInboundContext.SerializarRecalculoAsync(Guid contratoId) =>
        BloquearCumplimientoAsync(contratoId, compartido: false);

    private Task BloquearCumplimientoAsync(Guid contratoId, bool compartido)
    {
        if (Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.ReadCommitted
            || TenantPropietarioId is not { } tenantId)
            throw new InvalidOperationException("El cumplimiento Inbound requiere una transacción READ COMMITTED del Tenant TCE.");

        return EstadoMaterializado.CerrojosEstadoMaterializado.BloquearAsync(this, [$"cumplimiento_inbound:{tenantId}:{contratoId}"], compartido);
    }
    public DbSet<CaeManager.Domain.Inbound.AutorizacionesLectura.AutorizacionLecturaDocumental> AutorizacionesLecturaDocumental => Set<CaeManager.Domain.Inbound.AutorizacionesLectura.AutorizacionLecturaDocumental>();
    IQueryable<CaeManager.Domain.Inbound.AutorizacionesLectura.AutorizacionLecturaDocumental> CaeManager.Application.Inbound.AutorizacionesLectura.IAutorizacionesLecturaQueryContext.AutorizacionesLecturaDocumental => AutorizacionesLecturaDocumental;
    public DbSet<CaeManager.Domain.Inbound.AutorizacionesLectura.AutorizacionLecturaTrabajador> AutorizacionesLecturaTrabajadores => Set<CaeManager.Domain.Inbound.AutorizacionesLectura.AutorizacionLecturaTrabajador>();
    IQueryable<CaeManager.Domain.Inbound.AutorizacionesLectura.AutorizacionLecturaTrabajador> CaeManager.Application.Inbound.AutorizacionesLectura.IAutorizacionesLecturaQueryContext.AutorizacionesLecturaTrabajadores => AutorizacionesLecturaTrabajadores;
    public DbSet<CaeManager.Domain.Inbound.PerfilesTrabajador.PerfilTrabajador> PerfilesTrabajador => Set<CaeManager.Domain.Inbound.PerfilesTrabajador.PerfilTrabajador>();
    public DbSet<CaeManager.Domain.Inbound.PerfilesTrabajador.CorreccionPerfilTrabajador> CorreccionesPerfilTrabajador => Set<CaeManager.Domain.Inbound.PerfilesTrabajador.CorreccionPerfilTrabajador>();
    // B-29: Información del Centro del Tenant TCE, sus versiones y los acuses de las Empresas contratistas (estos solo los
    // escribe la función definer del Tenant TEC; el runtime solo los lee).
    public DbSet<CaeManager.Domain.Inbound.InformacionCentro.DocumentoInformacionCentro> DocumentosInformacionCentro => Set<CaeManager.Domain.Inbound.InformacionCentro.DocumentoInformacionCentro>();
    public DbSet<CaeManager.Domain.Inbound.InformacionCentro.VersionInformacionCentro> VersionesInformacionCentro => Set<CaeManager.Domain.Inbound.InformacionCentro.VersionInformacionCentro>();
    public DbSet<CaeManager.Domain.Inbound.InformacionCentro.AcuseInformacionCentro> AcusesInformacionCentro => Set<CaeManager.Domain.Inbound.InformacionCentro.AcuseInformacionCentro>();
    IQueryable<CaeManager.Domain.Inbound.InformacionCentro.DocumentoInformacionCentro> CaeManager.Application.Inbound.InformacionCentro.IInformacionCentroQueryContext.DocumentosInformacionCentro => DocumentosInformacionCentro.AsNoTracking();
    IQueryable<CaeManager.Domain.Inbound.InformacionCentro.VersionInformacionCentro> CaeManager.Application.Inbound.InformacionCentro.IInformacionCentroQueryContext.VersionesInformacionCentro => VersionesInformacionCentro.AsNoTracking();
    IQueryable<CaeManager.Domain.Inbound.InformacionCentro.AcuseInformacionCentro> CaeManager.Application.Inbound.InformacionCentro.IInformacionCentroQueryContext.AcusesInformacionCentro => AcusesInformacionCentro.AsNoTracking();
    // B-09a (CA-22, D-5): consentimiento único del Tenant TEC, su confirmación y su revocación por Tenant TCE. Los lee
    // «Quién lee mis documentos» (B-09b, IConsentimientoLecturaQueryContext).
    IQueryable<CaeManager.Application.Inbound.ConsentimientoLectura.EmpresaAutorizanteTec> CaeManager.Application.Inbound.ConsentimientoLectura.IConsentimientoLecturaQueryContext.EmpresasAutorizantes =>
        Empresas.Where(e => e.EsPropia && !e.EstaEliminado)
            .Select(e => new CaeManager.Application.Inbound.ConsentimientoLectura.EmpresaAutorizanteTec(e.RazonSocial, e.Cif, e.Id));

    public DbSet<CaeManager.Domain.Inbound.ConsentimientoLectura.AsignacionTrabajadorContratoAcceso> AsignacionesTrabajadorContratoAcceso => Set<CaeManager.Domain.Inbound.ConsentimientoLectura.AsignacionTrabajadorContratoAcceso>();
    IQueryable<CaeManager.Domain.Inbound.ConsentimientoLectura.AsignacionTrabajadorContratoAcceso> CaeManager.Application.Inbound.ConsentimientoLectura.IConsentimientoLecturaQueryContext.AsignacionesTrabajadorContratoAcceso => AsignacionesTrabajadorContratoAcceso;
    public DbSet<CaeManager.Domain.Inbound.ConsentimientoLectura.ConfirmacionTenantTce> ConfirmacionesTenantTce => Set<CaeManager.Domain.Inbound.ConsentimientoLectura.ConfirmacionTenantTce>();
    IQueryable<CaeManager.Domain.Inbound.ConsentimientoLectura.ConfirmacionTenantTce> CaeManager.Application.Inbound.ConsentimientoLectura.IConsentimientoLecturaQueryContext.ConfirmacionesTenantTce => ConfirmacionesTenantTce;
    public DbSet<CaeManager.Domain.Inbound.ConsentimientoLectura.ConsentimientoLecturaDocumental> ConsentimientosLecturaDocumental => Set<CaeManager.Domain.Inbound.ConsentimientoLectura.ConsentimientoLecturaDocumental>();
    IQueryable<CaeManager.Domain.Inbound.ConsentimientoLectura.ConsentimientoLecturaDocumental> CaeManager.Application.Inbound.ConsentimientoLectura.IConsentimientoLecturaQueryContext.ConsentimientosLecturaDocumental => ConsentimientosLecturaDocumental;
    // Primer acceso de la Empresa contratista: constancia de que continuó sin autorizar. No da ni quita lectura.
    public DbSet<CaeManager.Domain.Inbound.ConsentimientoLectura.ContinuacionSinAutorizacion> ContinuacionesSinAutorizacion => Set<CaeManager.Domain.Inbound.ConsentimientoLectura.ContinuacionSinAutorizacion>();
    IQueryable<CaeManager.Domain.Inbound.ConsentimientoLectura.ContinuacionSinAutorizacion> CaeManager.Application.Inbound.ConsentimientoLectura.IConsentimientoLecturaQueryContext.ContinuacionesSinAutorizacion => ContinuacionesSinAutorizacion;
    public DbSet<CaeManager.Domain.Inbound.ConsentimientoLectura.RevocacionLecturaTenantTce> RevocacionesLecturaTenantTce => Set<CaeManager.Domain.Inbound.ConsentimientoLectura.RevocacionLecturaTenantTce>();
    IQueryable<CaeManager.Domain.Inbound.ConsentimientoLectura.RevocacionLecturaTenantTce> CaeManager.Application.Inbound.ConsentimientoLectura.IConsentimientoLecturaQueryContext.RevocacionesLecturaTenantTce => RevocacionesLecturaTenantTce;
    // X-3: app_inbound_senalar entrega el aviso inmediato al Tenant TCE y app_inbound_recuperar_senal recupera
    // los avisos de Documentos desde el Tenant TEC. El consumo en el Tenant TCE es independiente (B-12b).
    public DbSet<CaeManager.Domain.Inbound.Senales.SenalInbound> SenalesInbound => Set<CaeManager.Domain.Inbound.Senales.SenalInbound>();
    // B-21b (IN-D7 y D-4): índice de documentos por validar del Tenant TCE, solo metadatos. Sin escritor ni lector todavía:
    // lo escribe el procesador de señales (B-12b) y lo leen el selector de reclamación y la cola de Documentación pendiente.
    public DbSet<CaeManager.Domain.Inbound.PendientesValidacion.PendienteValidacionInbound> PendientesValidacionInbound => Set<CaeManager.Domain.Inbound.PendientesValidacion.PendienteValidacionInbound>();
    IQueryable<CaeManager.Domain.Inbound.PendientesValidacion.PendienteValidacionInbound> CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion.IPendientesValidacionInboundQueryContext.PendientesValidacionInbound => PendientesValidacionInbound;
    public DbSet<CaeManager.Domain.Inbound.ControlAcceso.UsuarioControlAccesoCentro> UsuariosControlAccesoCentro => Set<CaeManager.Domain.Inbound.ControlAcceso.UsuarioControlAccesoCentro>();
    // Inbound M1, PR 3: registro de las lecturas entre Tenants. Solo lo inserta la base (app_inbound_*); EF solo lo lee.
    public DbSet<CaeManager.Domain.Inbound.AutorizacionesLectura.AccesoLecturaInbound> AccesosLecturaInbound => Set<CaeManager.Domain.Inbound.AutorizacionesLectura.AccesoLecturaInbound>();
    IQueryable<CaeManager.Application.Inbound.ConsentimientoLectura.DocumentoDelRegistroTec> CaeManager.Application.Inbound.ConsentimientoLectura.IConsentimientoLecturaQueryContext.DocumentosDelRegistro =>
        from documento in Documentos
        join tipo in TiposDocumento on documento.TipoDocumentoId equals tipo.Id
        select new CaeManager.Application.Inbound.ConsentimientoLectura.DocumentoDelRegistroTec
        {
            DocumentoId = documento.Id,
            Tipo = tipo.Nombre,
            FechaEmision = documento.FechaEmision,
            // Una baja del titular del Documento conserva la apertura sin mostrar el nombre.
            TitularDocumento = documento.AnonimizadoEnUtc != null ? null
                : documento.TrabajadorId != null
                    ? Trabajadores.Where(t => t.Id == documento.TrabajadorId && !t.EstaEliminado && t.AnonimizadoEnUtc == null)
                        .Select(t => t.Nombre + " " + t.Apellidos).FirstOrDefault()
                : documento.VehiculoId != null
                    ? Vehiculos.Where(v => v.Id == documento.VehiculoId && !v.EstaEliminado)
                        .Select(v => v.Nombre + " (" + v.NumeroPlaca + ")").FirstOrDefault()
                : Empresas.Where(e => e.Id == documento.EmpresaId && !e.EstaEliminado)
                    .Select(e => e.RazonSocial).FirstOrDefault(),
        };

    IQueryable<CaeManager.Domain.Inbound.AutorizacionesLectura.AccesoLecturaInbound> CaeManager.Application.Inbound.ConsentimientoLectura.IConsentimientoLecturaQueryContext.AccesosLecturaInbound => AccesosLecturaInbound;
    public DbSet<CaeManager.Domain.Seguridad.RegistroInicioSesion> RegistrosInicioSesion => Set<CaeManager.Domain.Seguridad.RegistroInicioSesion>();
    public DbSet<CaeManager.Domain.Seguridad.PoliticaPaisesInicioSesion> PoliticasPaisesInicioSesion => Set<CaeManager.Domain.Seguridad.PoliticaPaisesInicioSesion>();
    // Revocación en servidor de la sesión de cookie (claim talveg:sid). Ver RegistroSesionesUsuario.
    public DbSet<CaeManager.Domain.Seguridad.SesionUsuario> SesionesUsuario => Set<CaeManager.Domain.Seguridad.SesionUsuario>();
    // Inbound M1, PR 4: copia de evidencia validada, en el Tenant del Cliente empresarial.
    public DbSet<CaeManager.Domain.Inbound.EvidenciasInbound.EvidenciaInbound> EvidenciasInbound => Set<CaeManager.Domain.Inbound.EvidenciasInbound.EvidenciaInbound>();
    IQueryable<CaeManager.Domain.Inbound.EvidenciasInbound.EvidenciaInbound> CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.IEvidenciasInboundQueryContext.EvidenciasInbound => EvidenciasInbound;
    // La migración administra la tabla. El rol de ejecución solo puede leer estas dos columnas.
    private sealed record RevisionDeIdentidad(Guid TenantId, Guid EvidenciaId);

    IQueryable<Guid>? CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.IEvidenciasInboundQueryContext.PendientesDeIdentidad =>
        Set<RevisionDeIdentidad>().Where(r => r.TenantId == tenantActual.TenantId).Select(r => r.EvidenciaId);

    private static Guid? TestigoRevisionDiferida(Guid evidenciaId) =>
        throw new InvalidOperationException("El testigo de la revisión solo se consulta en PostgreSQL.");

    IQueryable<CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.RevisionIdentidadVisible>?
        CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.IEvidenciasInboundQueryContext.RevisionesVisibles =>
        Set<RevisionDeIdentidad>().Where(r => r.TenantId == tenantActual.TenantId)
            .Select(r => new CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.RevisionIdentidadVisible
            {
                EvidenciaId = r.EvidenciaId,
                TestigoDiferido = TestigoRevisionDiferida(r.EvidenciaId)
            });

    CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.ConfirmarLoteCaducidades
        CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.IEvidenciasInboundQueryContext.EvidenciasDeTrabajadoresParaCaducidades(DateOnly dia)
    {
        var id = ExigirTenantDeProceso();
        return (evidencias, ct) =>
        {
            if (ExigirTenantDeProceso() != id)
                throw new InvalidOperationException("El Tenant TCE de la pasada ha cambiado antes de consultar el lote.");

            // Una sola fila del catálogo por lote. PostgreSQL toma el Tenant TCE exclusivamente de la firma.
            return Tenants.Where(t => t.Id == id)
                .Select(t => EvidenciasConfirmadasParaCaducidades(evidencias, dia)).SingleAsync(ct);
        };

        Guid ExigirTenantDeProceso()
        {
            if (AmbitoActorAuditoria.TipoActorActual != TipoActor.Sistema
                || AmbitoTenantExplicito.TenantIdActual is not { } tenant || tenant == Guid.Empty || tenantActual.TenantId != tenant)
                throw new InvalidOperationException("La lectura de caducidades requiere el Actor Sistema y un Tenant TCE explícito.");
            return tenant;
        }
    }

    // B-22: veredicto previo a la copia, con su ventana de Deshacer; la evidencia nace al materializarse.
    public DbSet<CaeManager.Domain.Inbound.EvidenciasInbound.VeredictoInbound> VeredictosInbound => Set<CaeManager.Domain.Inbound.EvidenciasInbound.VeredictoInbound>();
    public DbSet<CaeManager.Domain.Inbound.EvidenciasInbound.ObservacionSombraInbound> ObservacionesSombraInbound => Set<CaeManager.Domain.Inbound.EvidenciasInbound.ObservacionSombraInbound>();
    IQueryable<CaeManager.Domain.Inbound.EvidenciasInbound.VeredictoInbound> CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.IVeredictosInboundQueryContext.VeredictosInbound => VeredictosInbound.AsNoTracking();
    // Traza y contador compartidos por el cotejo y el vínculo por CIF (B-07). El runtime solo tiene SELECT.
    public DbSet<CaeManager.Domain.Inbound.ContratosAcceso.ConsultaCifInbound> ConsultasCifInbound => Set<CaeManager.Domain.Inbound.ContratosAcceso.ConsultaCifInbound>();
    // Qué Tenant TCE dio de alta a un Trabajador del Tenant TEC. El runtime solo tiene SELECT.
    public DbSet<CaeManager.Domain.Inbound.ConsentimientoLectura.AltaTrabajadorPorTce> AltasTrabajadorPorTce => Set<CaeManager.Domain.Inbound.ConsentimientoLectura.AltaTrabajadorPorTce>();
    // Control de acceso físico (AF-02): credencial de un Trabajador en el Tenant TCE, sin FK hacia el otro Tenant.
    public DbSet<CaeManager.Domain.Inbound.AccesoFisico.CredencialAcceso> CredencialesAcceso => Set<CaeManager.Domain.Inbound.AccesoFisico.CredencialAcceso>();
    // Control de acceso físico (AF-06): bitácora de solo inserción. Escriben en ella los comandos de entrada y salida de AF-06b.
    public DbSet<CaeManager.Domain.Inbound.AccesoFisico.RegistroAcceso> RegistrosAcceso => Set<CaeManager.Domain.Inbound.AccesoFisico.RegistroAcceso>();
    // La bitácora de ingresos (AF-08) la lee por aquí, con el filtro de Tenant y la RLS del DbSet.
    IQueryable<CaeManager.Domain.Inbound.AccesoFisico.RegistroAcceso> CaeManager.Application.Inbound.AccesoFisico.Bitacora.IBitacoraAccesoQueryContext.RegistrosAcceso => RegistrosAcceso;
    IQueryable<Guid> CaeManager.Application.Inbound.AccesoFisico.Bitacora.IBitacoraAccesoQueryContext.EntradasConCredencialEmitida(Guid centroId) =>
        RegistrosAcceso.Where(r => r.CentroId == centroId && r.Tipo == CaeManager.Domain.Inbound.AccesoFisico.TipoRegistroAcceso.Entrada
            && CredencialesAcceso.Any(c => c.Id == r.CredencialId && c.TenantOrigenId == r.TenantOrigenId
                && c.TrabajadorOrigenId == r.TrabajadorOrigenId && c.Estado == CaeManager.Domain.Inbound.AccesoFisico.EstadoCredencialAcceso.Emitida))
            .Select(r => r.Id);
    IQueryable<CaeManager.Application.Inbound.AccesoFisico.Bitacora.DocumentoDeCredencial> CaeManager.Application.Inbound.AccesoFisico.Bitacora.IBitacoraAccesoQueryContext.DocumentosDeCredencial(IReadOnlyCollection<Guid> credencialIds) =>
        CredencialesAcceso.Where(c => credencialIds.Contains(c.Id))
            .Select(c => new CaeManager.Application.Inbound.AccesoFisico.Bitacora.DocumentoDeCredencial(c.Id, c.SujetoDocumentoIdentidad));
    // Control de acceso físico (AF-16a): qué campos lleva el carné del Tenant TCE, una plantilla por Tenant.
    public DbSet<CaeManager.Domain.Inbound.AccesoFisico.PlantillaCredencial> PlantillasCredencial => Set<CaeManager.Domain.Inbound.AccesoFisico.PlantillaCredencial>();
    IQueryable<CaeManager.Domain.Inbound.AccesoFisico.PlantillaCredencial> CaeManager.Application.Inbound.AccesoFisico.PlantillasCredencial.IPlantillaCredencialQueryContext.PlantillasCredencial => PlantillasCredencial.AsNoTracking();
    // Configuración de Inbound del Tenant TCE (IN-40a): una por Tenant, versionada, y su historial de cambios, solo inserción.
    public DbSet<CaeManager.Domain.Inbound.Configuracion.ConfiguracionInboundTenant> ConfiguracionesInboundTenant => Set<CaeManager.Domain.Inbound.Configuracion.ConfiguracionInboundTenant>();
    public DbSet<CaeManager.Domain.Inbound.Configuracion.CambioConfiguracionInbound> CambiosConfiguracionInbound => Set<CaeManager.Domain.Inbound.Configuracion.CambioConfiguracionInbound>();
    public DbSet<CaeManager.Domain.Inbound.Configuracion.ReglaAvisoTenantInbound> ReglasAvisoInbound => Set<CaeManager.Domain.Inbound.Configuracion.ReglaAvisoTenantInbound>();
    public DbSet<CaeManager.Domain.Inbound.Configuracion.ReglaAvisoCentroInbound> ReglasAvisoCentrosInbound => Set<CaeManager.Domain.Inbound.Configuracion.ReglaAvisoCentroInbound>();
    public DbSet<CaeManager.Domain.Inbound.Configuracion.GrupoDestinoAvisoInbound> GruposDestinoAvisoInbound => Set<CaeManager.Domain.Inbound.Configuracion.GrupoDestinoAvisoInbound>();
    public DbSet<CaeManager.Domain.Inbound.Configuracion.AvisoProgramadoInbound> AvisosProgramados => Set<CaeManager.Domain.Inbound.Configuracion.AvisoProgramadoInbound>();
    public DbSet<CaeManager.Domain.Inbound.Configuracion.EntregaAvisoInbound> EntregasAvisoInbound => Set<CaeManager.Domain.Inbound.Configuracion.EntregaAvisoInbound>();
    // Su lectura (IN-40b), sin seguimiento, con el filtro de Tenant y la RLS de los DbSet.
    IQueryable<CaeManager.Domain.Inbound.Configuracion.ConfiguracionInboundTenant> CaeManager.Application.Inbound.ConfiguracionTenant.IConfiguracionInboundQueryContext.ConfiguracionesInboundTenant => ConfiguracionesInboundTenant.AsNoTracking();
    IQueryable<CaeManager.Domain.Inbound.Configuracion.CambioConfiguracionInbound> CaeManager.Application.Inbound.ConfiguracionTenant.IConfiguracionInboundQueryContext.CambiosConfiguracionInbound => CambiosConfiguracionInbound.AsNoTracking();
    // Estado materializado: las tablas (PR 2), que escribe el recálculo (PR 3 y 4) y leen los lectores de Centro (PR 6) por
    // IEstadoMaterializadoQueryContext.
    public DbSet<CaeManager.Domain.EstadoMaterializado.EstadoRequisito> EstadosRequisito => Set<CaeManager.Domain.EstadoMaterializado.EstadoRequisito>();
    public DbSet<CaeManager.Domain.EstadoMaterializado.EstadoEnPlataforma> EstadosPlataforma => Set<CaeManager.Domain.EstadoMaterializado.EstadoEnPlataforma>();
    public DbSet<CaeManager.Domain.EstadoMaterializado.EstadoEntidad> EstadosEntidad => Set<CaeManager.Domain.EstadoMaterializado.EstadoEntidad>();
    public DbSet<CaeManager.Domain.EstadoMaterializado.VersionEstadoTenant> VersionesEstadoTenant => Set<CaeManager.Domain.EstadoMaterializado.VersionEstadoTenant>();
    public DbSet<CaeManager.Domain.EstadoMaterializado.RecalculoPendiente> RecalculosPendientes => Set<CaeManager.Domain.EstadoMaterializado.RecalculoPendiente>();
    public DbSet<EventoTransaccional> EventosBandejaSalida => Set<EventoTransaccional>();
    internal IQueryable<EventoTransaccional> EventosDeTipo(string tipo) =>
        Set<EventoTransaccional>().Where(e => e.Tipo == tipo);
    public DbSet<MarcaDeProcesamiento> ProcesamientosEventoBandejaSalida => Set<MarcaDeProcesamiento>();
    IQueryable<CaeManager.Domain.EstadoMaterializado.EstadoEntidad> CaeManager.Application.EstadoMaterializado.IEstadoMaterializadoQueryContext.EstadosEntidad => EstadosEntidad;
    IQueryable<CaeManager.Domain.EstadoMaterializado.EstadoRequisito> CaeManager.Application.EstadoMaterializado.IEstadoMaterializadoQueryContext.EstadosRequisito => EstadosRequisito;
    IQueryable<CaeManager.Domain.EstadoMaterializado.VersionEstadoTenant> CaeManager.Application.EstadoMaterializado.IEstadoMaterializadoQueryContext.VersionesEstadoTenant => VersionesEstadoTenant;
    IQueryable<CaeManager.Domain.EstadoMaterializado.RecalculoPendiente> CaeManager.Application.EstadoMaterializado.IEstadoMaterializadoQueryContext.RecalculosPendientes => RecalculosPendientes;
    public DbSet<PlantillaRequisitosEvento> PlantillasRequisitosEvento => Set<PlantillaRequisitosEvento>();
    IQueryable<PlantillaRequisitosEvento> IRequisitosEventoQueryContext.PlantillasRequisitosEvento => PlantillasRequisitosEvento;
    public DbSet<PlantillaRequisitosEventoTipo> PlantillasRequisitosEventoTipos => Set<PlantillaRequisitosEventoTipo>();
    IQueryable<PlantillaRequisitosEventoTipo> IRequisitosEventoQueryContext.PlantillasRequisitosEventoTipos => PlantillasRequisitosEventoTipos;
    public DbSet<DelegacionTenant> DelegacionesTenant => Set<DelegacionTenant>();
    IQueryable<DelegacionTenant> ITenantsQueryContext.DelegacionesTenant => DelegacionesTenant;
    IQueryable<DelegacionTenant> CaeManager.Application.Operaciones.IOperacionesQueryContext.DelegacionesTenant => DelegacionesTenant;
    public DbSet<CaeManager.Domain.Soporte.RegistroActividadSoporte> RegistrosActividadSoporte => Set<CaeManager.Domain.Soporte.RegistroActividadSoporte>();
    IQueryable<CaeManager.Domain.Soporte.RegistroActividadSoporte> ITenantsQueryContext.RegistrosActividadSoporte => RegistrosActividadSoporte;
    public DbSet<AceptacionTerminos> AceptacionesTerminos => Set<AceptacionTerminos>();
    public DbSet<CaeManager.Domain.Cumplimiento.AceptacionContractualTenant> AceptacionesContractualesTenant
        => Set<CaeManager.Domain.Cumplimiento.AceptacionContractualTenant>();
    public DbSet<CaeManager.Domain.Cumplimiento.AcuseAceptacionContractualTenant> AcusesAceptacionContractualTenant
        => Set<CaeManager.Domain.Cumplimiento.AcuseAceptacionContractualTenant>();
    public DbSet<CaeManager.Domain.Cumplimiento.InstruccionTratamientoIaTenantPropietario> InstruccionesTratamientoIaTenantPropietario
        => Set<CaeManager.Domain.Cumplimiento.InstruccionTratamientoIaTenantPropietario>();
    public DbSet<CaeManager.Domain.Cumplimiento.Subencargados.Subencargado> Subencargados
        => Set<CaeManager.Domain.Cumplimiento.Subencargados.Subencargado>();
    public DbSet<CaeManager.Domain.Cumplimiento.Subencargados.AvisoCambioSubencargado> AvisosCambioSubencargado
        => Set<CaeManager.Domain.Cumplimiento.Subencargados.AvisoCambioSubencargado>();
    public DbSet<CaeManager.Domain.Cumplimiento.Subencargados.ObjecionSubencargado> ObjecionesSubencargado
        => Set<CaeManager.Domain.Cumplimiento.Subencargados.ObjecionSubencargado>();
    public DbSet<CaeManager.Domain.VigilanciaNormativa.AvisoRevisionNormativa> AvisosRevisionNormativa => Set<CaeManager.Domain.VigilanciaNormativa.AvisoRevisionNormativa>();
    IQueryable<CaeManager.Domain.VigilanciaNormativa.AvisoRevisionNormativa> CaeManager.Application.VigilanciaNormativa.IVigilanciaNormativaQueryContext.AvisosRevisionNormativa => AvisosRevisionNormativa;
    public DbSet<ReclamacionDocumental> ReclamacionesDocumentales => Set<ReclamacionDocumental>();
    IQueryable<ReclamacionDocumental> IReclamacionesQueryContext.ReclamacionesDocumentales => ReclamacionesDocumentales;
    public DbSet<ReclamacionDocumentalDocumento> ReclamacionesDocumentalesDocumento => Set<ReclamacionDocumentalDocumento>();
    public DbSet<EnvioReclamacion> EnviosReclamacion => Set<EnvioReclamacion>();
    public DbSet<ContactoSeguridadTenant> ContactosSeguridadTenant => Set<ContactoSeguridadTenant>();
    public DbSet<ConcesionCapacidadTenant> ConcesionesCapacidadTenant => Set<ConcesionCapacidadTenant>();
    public DbSet<CaeManager.Domain.DerechosInteresado.SolicitudDerechoInteresado> SolicitudesDerechoInteresado =>
        Set<CaeManager.Domain.DerechosInteresado.SolicitudDerechoInteresado>();
    IQueryable<ReclamacionDocumentalDocumento> IReclamacionesQueryContext.ReclamacionesDocumentalesDocumento => ReclamacionesDocumentalesDocumento;
    public DbSet<CaeManager.Domain.Contactos.ContactoAgenda> ContactosAgenda => Set<CaeManager.Domain.Contactos.ContactoAgenda>();
    IQueryable<CaeManager.Domain.Contactos.ContactoAgenda> CaeManager.Application.Contactos.IContactosAgendaQueryContext.ContactosAgenda => ContactosAgenda;
    public DbSet<CaeManager.Domain.Contactos.ContactoAgendaTipoDocumento> ContactosAgendaTiposDocumento => Set<CaeManager.Domain.Contactos.ContactoAgendaTipoDocumento>();
    IQueryable<CaeManager.Domain.Contactos.ContactoAgendaTipoDocumento> CaeManager.Application.Contactos.IContactosAgendaQueryContext.ContactosAgendaTiposDocumento => ContactosAgendaTiposDocumento;
    public DbSet<CaeManager.Domain.Contactos.ContactoAgendaRol> ContactosAgendaRoles => Set<CaeManager.Domain.Contactos.ContactoAgendaRol>();
    IQueryable<CaeManager.Domain.Contactos.ContactoAgendaRol> CaeManager.Application.Contactos.IContactosAgendaQueryContext.ContactosAgendaRoles => ContactosAgendaRoles;
    public DbSet<CaeManager.Domain.Plantillas.PlantillaDocumento> PlantillasDocumento => Set<CaeManager.Domain.Plantillas.PlantillaDocumento>();
    IQueryable<CaeManager.Domain.Plantillas.PlantillaDocumento> CaeManager.Application.Plantillas.IPlantillasQueryContext.PlantillasDocumento => PlantillasDocumento;
    public DbSet<CaeManager.Domain.Plantillas.PlantillaDocumentoVersion> PlantillasDocumentoVersion => Set<CaeManager.Domain.Plantillas.PlantillaDocumentoVersion>();
    IQueryable<CaeManager.Domain.Plantillas.PlantillaDocumentoVersion> CaeManager.Application.Plantillas.IPlantillasQueryContext.PlantillasDocumentoVersion => PlantillasDocumentoVersion;
    public DbSet<CaeManager.Domain.Plantillas.PlantillaElemento> PlantillasElemento => Set<CaeManager.Domain.Plantillas.PlantillaElemento>();
    IQueryable<CaeManager.Domain.Plantillas.PlantillaElemento> CaeManager.Application.Plantillas.IPlantillasQueryContext.PlantillasElemento => PlantillasElemento;
    public DbSet<CaeManager.Domain.Plantillas.ConocimientoDeteccionCampo> ConocimientosDeteccionCampo => Set<CaeManager.Domain.Plantillas.ConocimientoDeteccionCampo>();
    IQueryable<CaeManager.Domain.Plantillas.ConocimientoDeteccionCampo> CaeManager.Application.Plantillas.IPlantillasQueryContext.ConocimientosDeteccionCampo => ConocimientosDeteccionCampo;
    public DbSet<CaeManager.Domain.Plantillas.DocumentoGenerado> DocumentosGenerados => Set<CaeManager.Domain.Plantillas.DocumentoGenerado>();
    IQueryable<CaeManager.Domain.Plantillas.DocumentoGenerado> CaeManager.Application.Plantillas.IPlantillasQueryContext.DocumentosGenerados => DocumentosGenerados;
    public DbSet<CaeManager.Domain.Plantillas.LoteGeneracionDocumento> LotesGeneracionDocumento => Set<CaeManager.Domain.Plantillas.LoteGeneracionDocumento>();
    IQueryable<CaeManager.Domain.Plantillas.LoteGeneracionDocumento> CaeManager.Application.Plantillas.IPlantillasQueryContext.LotesGeneracionDocumento => LotesGeneracionDocumento;
    public DbSet<CaeManager.Domain.Plantillas.ItemGeneracionDocumento> ItemsGeneracionDocumento => Set<CaeManager.Domain.Plantillas.ItemGeneracionDocumento>();
    IQueryable<CaeManager.Domain.Plantillas.ItemGeneracionDocumento> CaeManager.Application.Plantillas.IPlantillasQueryContext.ItemsGeneracionDocumento => ItemsGeneracionDocumento;
    public DbSet<CaeManager.Domain.Retencion.SolicitudPurga> SolicitudesPurga => Set<CaeManager.Domain.Retencion.SolicitudPurga>();
    IQueryable<CaeManager.Domain.Retencion.SolicitudPurga> IRetencionQueryContext.SolicitudesPurga => SolicitudesPurga;
    public DbSet<CaeManager.Domain.Retencion.IncidenciaPurga> IncidenciasPurga => Set<CaeManager.Domain.Retencion.IncidenciaPurga>();
    public DbSet<CaeManager.Domain.Retencion.DocumentoPropuestoPurga> DocumentosPropuestosPurga => Set<CaeManager.Domain.Retencion.DocumentoPropuestoPurga>();
    IQueryable<CaeManager.Domain.Retencion.DocumentoPropuestoPurga> IRetencionQueryContext.DocumentosPropuestosPurga => DocumentosPropuestosPurga;
    IQueryable<CaeManager.Application.Retencion.FinDeVisitaDeTrabajador> IRetencionQueryContext.FinesDeVisita =>
        CaeManager.Application.Visitas.FinesDeVisitaDeTrabajadores.De(Visitas, VisitasTrabajadores);

    /// <summary>
    /// Las asignaciones de Operador Delegado que conceden su rol: excluye las
    /// revocadas (P8, 2026-09-23). Es la única vía de lectura, así que ningún
    /// lector —rol efectivo, selector de Context Workspace, directorio de
    /// /usuarios, revalidación, reapertura de carteras— puede ver ni reactivar
    /// una revocada sin nombrarla a propósito. No lleva HasQueryFilter porque
    /// la entidad no es EntidadConTenant (ver ModeloTenantTests).
    /// </summary>
    public IQueryable<AsignacionOperadorDelegado> AsignacionesOperadorDelegado =>
        Set<AsignacionOperadorDelegado>().Where(a => a.RevocadaEnUtc == null);

    /// <summary>
    /// La tabla completa, revocadas incluidas. Para dar de alta y borrar filas
    /// (la retirada de un Tenant de demostración) y para el historial; nunca
    /// para decidir qué rol concede una persona.
    /// </summary>
    public DbSet<AsignacionOperadorDelegado> AsignacionesOperadorDelegadoConRevocadas => Set<AsignacionOperadorDelegado>();
    IQueryable<AsignacionOperadorDelegado> ITenantsQueryContext.AsignacionesOperadorDelegado => AsignacionesOperadorDelegado;
    public DbSet<AsignacionOperacion> AsignacionesOperacion => Set<AsignacionOperacion>();
    IQueryable<AsignacionOperacion> IOperacionesQueryContext.AsignacionesOperacion => AsignacionesOperacion;
    public DbSet<AsignacionCartera> AsignacionesCartera => Set<AsignacionCartera>();
    IQueryable<AsignacionCartera> IOperacionesQueryContext.AsignacionesCartera => AsignacionesCartera;
    IQueryable<Guid> IOperacionesQueryContext.TenantsSuspendidosIds =>
        Tenants.Where(t => t.Estado == EstadoTenant.Suspendido).Select(t => t.Id);
    IQueryable<AsignacionOperacion> IOperacionesQueryContext.OperacionesInboundAmparadas =>
        AsignacionesOperacion.Where(o => o.Servicio == ServicioCae.Inbound && FuncionAmparoInbound.Ampara(o.Id));
    public DbSet<SolicitudIncorporacionCartera> SolicitudesIncorporacionCartera => Set<SolicitudIncorporacionCartera>();
    public DbSet<EncargoAdministracion> EncargosAdministracion => Set<EncargoAdministracion>();
    IQueryable<EncargoAdministracion> CaeManager.Application.Tenants.IEncargosAdministracionQueryContext.EncargosAdministracion => EncargosAdministracion;
    public DbSet<PropuestaApoyoCartera> PropuestasApoyoCartera => Set<PropuestaApoyoCartera>();
    public DbSet<CaeManager.Domain.Plataforma.ConcesionPrivilegio> ConcesionesPrivilegio => Set<CaeManager.Domain.Plataforma.ConcesionPrivilegio>();
    IQueryable<CaeManager.Domain.Plataforma.EstadoBootstrapPlataforma> CaeManager.Application.Plataforma.IPlataformaQueryContext.EstadoBootstrapPlataforma => EstadoBootstrapPlataforma;

    IQueryable<CaeManager.Domain.Plataforma.ConcesionPrivilegio> CaeManager.Application.Plataforma.IPlataformaQueryContext.ConcesionesPrivilegio => ConcesionesPrivilegio;
    /// <summary>
    /// Estado del bootstrap de plataforma: una única fila con la identidad raíz
    /// designada por el despliegue y si el acto fundacional ya se consumió. No es
    /// fuente de autoridad —esa vive en las concesiones—, solo dice quién fue
    /// designado y si queda bootstrap.
    /// </summary>
    public DbSet<CaeManager.Domain.Plataforma.EstadoBootstrapPlataforma> EstadoBootstrapPlataforma
        => Set<CaeManager.Domain.Plataforma.EstadoBootstrapPlataforma>();

    /// <summary>
    /// Orden global del menú lateral (plano de Plataforma, fila única). Fuera del filtro de
    /// tenant porque no pertenece a ninguno; su RLS propia deja leer a todos y escribir solo al
    /// Actor de Plataforma TALVEG con concesión AdminPlataforma global.
    /// </summary>
    public DbSet<CaeManager.Domain.Plataforma.OrdenMenuLateral> OrdenMenuLateral
        => Set<CaeManager.Domain.Plataforma.OrdenMenuLateral>();

    public DbSet<CaeManager.Domain.Plataforma.SesionPrivilegiada> SesionesPrivilegiadas => Set<CaeManager.Domain.Plataforma.SesionPrivilegiada>();
    IQueryable<CaeManager.Domain.Plataforma.SesionPrivilegiada> CaeManager.Application.Plataforma.IPlataformaQueryContext.SesionesPrivilegiadas => SesionesPrivilegiadas;

    // Plano de Plataforma, sin TenantId ni filtro de EF: los lee solo un Actor de Plataforma
    // TALVEG con AdminPlataforma global (RLS actor_de_plataforma_lee) y no los escribe EF, sino
    // la función app_registrar_incidente_seguridad (RegistroIncidentesSeguridadEnBase); las decisiones y
    // los envíos del aviso, app_decidir_incidente_seguridad y app_reclamar/app_resolver_envio_aviso_seguridad
    // (IncidentesSeguridadPlataforma).
    public DbSet<CaeManager.Domain.Plataforma.IncidenteSeguridadSospechado> IncidentesSeguridadSospechados => Set<CaeManager.Domain.Plataforma.IncidenteSeguridadSospechado>();
    public DbSet<CaeManager.Domain.Plataforma.TransicionIncidenteSeguridad> TransicionesIncidenteSeguridad => Set<CaeManager.Domain.Plataforma.TransicionIncidenteSeguridad>();
    public DbSet<CaeManager.Domain.Plataforma.EnvioAvisoIncidenteSeguridad> EnviosAvisoIncidenteSeguridad => Set<CaeManager.Domain.Plataforma.EnvioAvisoIncidenteSeguridad>();

    // Auditoría de plataforma (O0-2): plano de Plataforma, sin TenantId ni filtro de EF. La leen y la
    // escriben solo quien tenga AdminPlataforma global vigente, el alta a su propio nombre, y
    // cae_app_runtime no tiene UPDATE ni DELETE (AnadeRegistrosAuditoriaPlataforma).
    public DbSet<CaeManager.Domain.Plataforma.RegistroAuditoriaPlataforma> RegistrosAuditoriaPlataforma => Set<CaeManager.Domain.Plataforma.RegistroAuditoriaPlataforma>();
    public DbSet<CaeManager.Domain.Plataforma.TenantAlcanzadoPorConcesion> TenantsAlcanzadosPorConcesion => Set<CaeManager.Domain.Plataforma.TenantAlcanzadoPorConcesion>();
    IQueryable<CaeManager.Domain.Plataforma.TenantAlcanzadoPorConcesion> CaeManager.Application.Plataforma.IPlataformaQueryContext.TenantsAlcanzadosPorConcesion => TenantsAlcanzadosPorConcesion;

    IQueryable<CaeManager.Application.Plataforma.ObjetivoDeConcesion> CaeManager.Application.Plataforma.IConcesionesAprovisionamientoQueryContext.ObjetivosDeConcesion =>
        from objetivo in TenantsAlcanzadosPorConcesion
        join tenant in Tenants on objetivo.TenantId equals tenant.Id
        select new CaeManager.Application.Plataforma.ObjetivoDeConcesion
        {
            ConcesionId = objetivo.ConcesionPrivilegioId,
            TenantObjetivoId = tenant.Id,
            Nombre = tenant.Nombre
        };

    IQueryable<CaeManager.Application.Plataforma.CuentaDePlataforma> CaeManager.Application.Plataforma.IConcesionesAprovisionamientoQueryContext.CuentasActivas
    {
        get
        {
            var limite = DateTimeOffset.UtcNow.Add(ApplicationUser.UmbralDeCuentaDesactivada);
            // Como en el directorio, el rol de origen debe ser inequívoco. La activación
            // admite también el acceso externo sin contraseña local.
            return from u in Users
                   join ur in UserRoles on u.Id equals ur.UserId
                   join r in Roles on ur.RoleId equals r.Id
                   where u.FechaBajaUtc == null && (u.LockoutEnd == null || u.LockoutEnd <= limite)
                       && !UserRoles.Any(otro => otro.UserId == u.Id && otro.RoleId != ur.RoleId)
                   select new CaeManager.Application.Plataforma.CuentaDePlataforma
                   {
                       Id = u.Id,
                       TenantId = u.TenantId,
                       SelloDeConcurrencia = u.ConcurrencyStamp,
                       Nombre = u.UserName ?? u.NombreCompleto,
                       Activada = !string.IsNullOrEmpty(u.PasswordHash) || UserLogins.Any(l => l.UserId == u.Id),
                       Rol = r.Name
                   };
        }
    }

    Task<Dictionary<Guid, string>> CaeManager.Application.Plataforma.IConcesionesAprovisionamientoQueryContext.NombresDeBeneficiariosAsync(
        Guid tenantOrigenId, Guid[] beneficiarios, CancellationToken cancellationToken) =>
        Users.Where(u => u.TenantId == tenantOrigenId && beneficiarios.Contains(u.Id))
            .Select(u => new { u.Id, Nombre = u.UserName ?? u.NombreCompleto })
            .ToDictionaryAsync(u => u.Id, u => u.Nombre, cancellationToken);

    IQueryable<CaeManager.Application.Plataforma.OrganizacionObjetivo> CaeManager.Application.Plataforma.IConcesionesAprovisionamientoQueryContext.OrganizacionesObjetivo =>
        Tenants.Select(t => new CaeManager.Application.Plataforma.OrganizacionObjetivo { Id = t.Id, Nombre = t.Nombre });

    public DbSet<Incidencia> Incidencias => Set<Incidencia>();
    IQueryable<Incidencia> IIncidenciasQueryContext.Incidencias => Incidencias;
    public DbSet<Conversacion> Conversaciones => Set<Conversacion>();
    IQueryable<Conversacion> IComunicacionesQueryContext.Conversaciones => Conversaciones;
    public DbSet<Mensaje> Mensajes => Set<Mensaje>();
    IQueryable<Mensaje> IComunicacionesQueryContext.Mensajes => Mensajes;
    public DbSet<ParticipanteConversacion> ParticipantesConversacion => Set<ParticipanteConversacion>();
    IQueryable<ParticipanteConversacion> IComunicacionesQueryContext.ParticipantesConversacion => ParticipantesConversacion;
    public DbSet<MacroRespuesta> MacrosRespuesta => Set<MacroRespuesta>();
    IQueryable<MacroRespuesta> IComunicacionesQueryContext.MacrosRespuesta => MacrosRespuesta;
    public DbSet<AdjuntoMensaje> AdjuntosMensaje => Set<AdjuntoMensaje>();
    IQueryable<AdjuntoMensaje> IComunicacionesQueryContext.AdjuntosMensaje => AdjuntosMensaje;

    internal Task<List<string>> ObtenerClavesAdjuntosConfirmadosAsync(
        Guid tenantPropietarioId, IReadOnlyList<string> claves, CancellationToken cancellationToken) =>
        AdjuntosMensaje.AsNoTracking()
            .Where(a => a.TenantId == tenantPropietarioId && claves.Contains(a.ArchivoUrl))
            .Select(a => a.ArchivoUrl)
            .Distinct()
            .ToListAsync(cancellationToken);

    public DbSet<SugerenciaVisitaCorreo> SugerenciasVisitaCorreo => Set<SugerenciaVisitaCorreo>();
    IQueryable<SugerenciaVisitaCorreo> IComunicacionesQueryContext.SugerenciasVisitaCorreo => SugerenciasVisitaCorreo;
    public DbSet<SugerenciaGestionCorreo> SugerenciasGestionCorreo => Set<SugerenciaGestionCorreo>();
    IQueryable<SugerenciaGestionCorreo> IComunicacionesQueryContext.SugerenciasGestionCorreo => SugerenciasGestionCorreo;
    public DbSet<DetalleSugerenciaGestionCorreo> DetallesSugerenciaGestionCorreo => Set<DetalleSugerenciaGestionCorreo>();
    IQueryable<DetalleSugerenciaGestionCorreo> IComunicacionesQueryContext.DetallesSugerenciaGestionCorreo => DetallesSugerenciaGestionCorreo;
    public DbSet<ClasificacionRuidoDetalleGestion> ClasificacionesRuidoDetalleGestion => Set<ClasificacionRuidoDetalleGestion>();
    IQueryable<ClasificacionRuidoDetalleGestion> IComunicacionesQueryContext.ClasificacionesRuidoDetalleGestion => ClasificacionesRuidoDetalleGestion;
    public DbSet<UltimoResumenNotificacionPlataforma> UltimosResumenesNotificacionPlataforma => Set<UltimoResumenNotificacionPlataforma>();
    public DbSet<SolicitudPrioridadDocumento> SolicitudesPrioridadDocumento => Set<SolicitudPrioridadDocumento>();
    IQueryable<SolicitudPrioridadDocumento> IComunicacionesQueryContext.SolicitudesPrioridadDocumento => SolicitudesPrioridadDocumento;
    public DbSet<CambioEstadoConversacion> CambiosEstadoConversacion => Set<CambioEstadoConversacion>();
    public DbSet<EventoConversacion> EventosConversacion => Set<EventoConversacion>();
    IQueryable<EventoConversacion> IComunicacionesQueryContext.EventosConversacion => EventosConversacion;
    public DbSet<AlertaCriticaConversacion> AlertasCriticasConversacion => Set<AlertaCriticaConversacion>();
    public DbSet<NotaInternaConversacion> NotasInternasConversacion => Set<NotaInternaConversacion>();
    IQueryable<NotaInternaConversacion> IComunicacionesQueryContext.NotasInternasConversacion => NotasInternasConversacion;
    public DbSet<PropuestaRecordatorioConversacion> PropuestasRecordatorioConversacion => Set<PropuestaRecordatorioConversacion>();
    IQueryable<PropuestaRecordatorioConversacion> IComunicacionesQueryContext.PropuestasRecordatorioConversacion => PropuestasRecordatorioConversacion;
    public DbSet<RespuestaSugerida> RespuestasSugeridas => Set<RespuestaSugerida>();
    IQueryable<RespuestaSugerida> IComunicacionesQueryContext.RespuestasSugeridas => RespuestasSugeridas;
    public DbSet<LecturaVegaAdjunto> LecturasVegaAdjunto => Set<LecturaVegaAdjunto>();
    IQueryable<LecturaVegaAdjunto> IComunicacionesQueryContext.LecturasVegaAdjunto => LecturasVegaAdjunto;
    public DbSet<TareaAsistente> TareasAsistente => Set<TareaAsistente>();
    IQueryable<TareaAsistente> CaeManager.Application.AsistenteIa.Tareas.ITareasAsistenteQueryContext.TareasAsistente => TareasAsistente;
    public DbSet<TurnoTareaAsistente> TurnosTareaAsistente => Set<TurnoTareaAsistente>();
    IQueryable<TurnoTareaAsistente> CaeManager.Application.AsistenteIa.Tareas.ITareasAsistenteQueryContext.TurnosTareaAsistente => TurnosTareaAsistente;
    public DbSet<PasoTareaAsistente> PasosTareaAsistente => Set<PasoTareaAsistente>();
    IQueryable<PasoTareaAsistente> CaeManager.Application.AsistenteIa.Tareas.ITareasAsistenteQueryContext.PasosTareaAsistente => PasosTareaAsistente;
    public DbSet<ClasificacionRuidoMensaje> ClasificacionesRuidoMensaje => Set<ClasificacionRuidoMensaje>();
    IQueryable<ClasificacionRuidoMensaje> IComunicacionesQueryContext.ClasificacionesRuidoMensaje => ClasificacionesRuidoMensaje;
    public DbSet<IntencionConversacion> IntencionesConversacion => Set<IntencionConversacion>();
    IQueryable<IntencionConversacion> IComunicacionesQueryContext.IntencionesConversacion => IntencionesConversacion;
    public DbSet<ClasificacionRelevanciaCae> ClasificacionesRelevanciaCae => Set<ClasificacionRelevanciaCae>();
    IQueryable<ClasificacionRelevanciaCae> IComunicacionesQueryContext.ClasificacionesRelevanciaCae => ClasificacionesRelevanciaCae;
    Task<T> IComunicacionesQueryContext.EnInstantaneaDeLecturaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken) =>
        InstantaneaDeLectura.EjecutarAsync(this, lectura, cancellationToken);
    Task<T> IComunicacionesQueryContext.EnInstantaneaDeLecturaEstrictaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken) =>
        InstantaneaDeLectura.EjecutarEstrictaAsync(this, lectura, cancellationToken);
    public DbSet<Gestion> Gestiones => Set<Gestion>();
    IQueryable<Gestion> IGestionesQueryContext.Gestiones => Gestiones;
    public DbSet<GestionAutomatica> GestionesAutomaticas => Set<GestionAutomatica>();
    IQueryable<GestionAutomatica> IGestionesQueryContext.GestionesAutomaticas => GestionesAutomaticas;
    public DbSet<PasoGestionAutomatica> PasosGestionAutomatica => Set<PasoGestionAutomatica>();
    IQueryable<PasoGestionAutomatica> IGestionesQueryContext.PasosGestionAutomatica => PasosGestionAutomatica;
    public DbSet<RegistroTiempoGestion> RegistrosTiempoGestion => Set<RegistroTiempoGestion>();
    IQueryable<RegistroTiempoGestion> ITelemetriaQueryContext.RegistrosTiempoGestion => RegistrosTiempoGestion;
    public DbSet<ClaveApi> ClavesApi => Set<ClaveApi>();
    IQueryable<ClaveApi> IApiKeysQueryContext.ClavesApi => ClavesApi;
    public DbSet<ClaveIntegracionTenant> ClavesIntegracionTenant => Set<ClaveIntegracionTenant>();
    public DbSet<UsoApiDiario> UsosApiDiarios => Set<UsoApiDiario>();
    public DbSet<PreferenciaDashboardUsuario> PreferenciasDashboardUsuario => Set<PreferenciaDashboardUsuario>();
    IQueryable<PreferenciaDashboardUsuario> IConfiguracionQueryContext.PreferenciasDashboardUsuario => PreferenciasDashboardUsuario;
    public DbSet<FiltroGuardado> FiltrosGuardados => Set<FiltroGuardado>();
    IQueryable<FiltroGuardado> IConfiguracionQueryContext.FiltrosGuardados => FiltrosGuardados;
    public DbSet<OrdenCajasFicha> OrdenesCajasFicha => Set<OrdenCajasFicha>();
    IQueryable<OrdenCajasFicha> IConfiguracionQueryContext.OrdenesCajasFicha => OrdenesCajasFicha;
    public DbSet<EstadoAutomatizacion> EstadosAutomatizacion => Set<EstadoAutomatizacion>();
    // Sin seguimiento, como ParametrosSistema: las filas las escriben trabajos en segundo plano de otro ámbito y el
    // panel, en un circuito largo, no puede quedarse con la ejecución anterior.
    IQueryable<EstadoAutomatizacion> IConfiguracionQueryContext.EstadosAutomatizacion => EstadosAutomatizacion.AsNoTracking();
    public DbSet<HistorialImportacion> HistorialImportaciones => Set<HistorialImportacion>();
    IQueryable<HistorialImportacion> IImportacionQueryContext.HistorialImportaciones => HistorialImportaciones;
    public DbSet<OperacionImportacion> OperacionesImportacion => Set<OperacionImportacion>();
    public DbSet<HistorialInforme> HistorialInformes => Set<HistorialInforme>();
    IQueryable<HistorialInforme> IReportesQueryContext.HistorialInformes => HistorialInformes;
    public DbSet<EventoRecienteUsuario> EventosRecientesUsuario => Set<EventoRecienteUsuario>();
    IQueryable<EventoRecienteUsuario> IBusquedaGlobalQueryContext.EventosRecientesUsuario => EventosRecientesUsuario;
    public DbSet<ConexionIntegracion> ConexionesIntegracion => Set<ConexionIntegracion>();
    IQueryable<ConexionIntegracion> IIntegracionesQueryContext.ConexionesIntegracion => ConexionesIntegracion;
    public DbSet<CredencialIntegracion> CredencialesIntegracion => Set<CredencialIntegracion>();
    public DbSet<ConexionPlataformaCae> ConexionesPlataformaCae => Set<ConexionPlataformaCae>();
    public DbSet<CredencialConexionPlataformaCae> CredencialesConexionPlataformaCae => Set<CredencialConexionPlataformaCae>();
    public DbSet<UsoConexionPlataformaCae> UsosConexionPlataformaCae => Set<UsoConexionPlataformaCae>();
    public DbSet<SuscripcionWebhook> SuscripcionesWebhook => Set<SuscripcionWebhook>();
    public DbSet<ReclamacionBuzonIntegracion> ReclamacionesBuzonIntegracion => Set<ReclamacionBuzonIntegracion>();
    public DbSet<EventoWebhook> EventosWebhook => Set<EventoWebhook>();
    public DbSet<SolicitudConexionMicrosoft365> SolicitudesConexionMicrosoft365 => Set<SolicitudConexionMicrosoft365>();
    public DbSet<LineaWhatsApp> LineasWhatsApp => Set<LineaWhatsApp>();
    IQueryable<LineaWhatsApp> IIntegracionesQueryContext.LineasWhatsApp => LineasWhatsApp;
    public DbSet<MiembroPoolLinea> MiembrosPoolLinea => Set<MiembroPoolLinea>();
    IQueryable<MiembroPoolLinea> IIntegracionesQueryContext.MiembrosPoolLinea => MiembrosPoolLinea;
    IQueryable<EventoWebhook> IIntegracionesQueryContext.EventosWebhook => EventosWebhook.AsNoTracking();
    public DbSet<ProveedorPlataformaCae> ProveedoresPlataformaCae => Set<ProveedorPlataformaCae>();
    IQueryable<ProveedorPlataformaCae> IProveedoresPlataformaCaeQueryContext.ProveedoresPlataformaCae => ProveedoresPlataformaCae;
    public DbSet<DominioProveedorPlataformaCae> DominiosProveedorPlataformaCae => Set<DominioProveedorPlataformaCae>();
    IQueryable<DominioProveedorPlataformaCae> IProveedoresPlataformaCaeQueryContext.DominiosProveedorPlataformaCae => DominiosProveedorPlataformaCae;
    public DbSet<ContactoWhatsApp> ContactosWhatsApp => Set<ContactoWhatsApp>();
    IQueryable<ContactoWhatsApp> IComunicacionesQueryContext.ContactosWhatsApp => ContactosWhatsApp;


    internal Guid? TenantPropietarioId => tenantActual.TenantId;

    // Otro contexto con el mismo Tenant, filtros e interceptores (RLS, sellado, auditoría, concurrencia), pero con su propio
    // rastreo: lo que guarda no arrastra lo pendiente de este.
    private readonly DbContextOptions<CaeManagerDbContext> _opciones = options;
    internal CaeManagerDbContext CrearContextoAparte() => new(_opciones, dataProtectionProvider, tenantActual);

    // Solo la transacción que ya bloqueó la asignación puede prestar su conexión de lectura a X-2.
    internal CaeManagerDbContext CrearLecturaDeSubida() => CrearContextoAparte();
    internal (Guid TransaccionId, CaeManagerDbContext Lectura)? AsignacionBloqueada { get; set; }
    internal CaeManagerDbContext? LecturaDeSubida =>
        AsignacionBloqueada is { } reserva && Database.CurrentTransaction?.TransactionId == reserva.TransaccionId
            ? reserva.Lectura
            : null;

    // Z5-7: se sobrescribe la sobrecarga con acceptAllChangesOnSuccess porque es la que
    // invocan todas las demás (SaveChangesAsync(ct) incluida): así ningún camino de guardado
    // asíncrono escapa a la traducción.
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        // Las auditorías que el llamador agregó a mano antes de guardar: un reintento las conserva. Las que el
        // interceptor construye en cada intento se descartan y se vuelven a construir.
        HashSet<RegistroAuditoria>? auditoriasDelLlamador = null;
        try
        {
            for (var intento = 1; ; intento++)
            {
                if (intento == 1)
                    auditoriasDelLlamador = AuditoriasPendientesSinDetectarCambios();
                try
                {
                    return await GuardarTraduciendoAsync(acceptAllChangesOnSuccess, cancellationToken);
                }
                catch (DbUpdateException ex) when (intento <= MaximoReintentosPorParYaExistente
                                                   && EsParDeAcreditacionYaExistente(ex))
                {
                    // Otra operación simultánea guardó el mismo par (Documento, acceso de plataforma) entre la lectura de la
                    // regla de alta y este guardado: el par ya existe, que es lo que el alta quería. Se quitan del guardado
                    // las acreditaciones que ya están en la base y se repite con el resto; el alta no falla por eso.
                    if (!await DescartarAcreditacionesYaExistentesAsync(auditoriasDelLlamador!, cancellationToken))
                        throw;
                }
                catch (DbUpdateException ex) when (intento <= MaximoReintentosPorParYaExistente
                                                   && EsRelacionVigenteYaExistente(ex))
                {
                    // Lo mismo con una Relación Empresarial: otra persona vinculó el mismo par entre la comprobación del alta y
                    // este guardado. Se conserva la suya y se guarda el resto.
                    if (!await DescartarRelacionesYaVigentesAsync(auditoriasDelLlamador!, cancellationToken))
                        throw;
                }
            }
        }
        finally
        {
            VersionesQueSoloSeComparan.Clear();
        }
    }

    /// <summary>
    /// Entidades cuya versión compara el próximo guardado sin renovarla, porque nada de ellas cambia. La petición la lee
    /// <see cref="Interceptors.ConcurrenciaOptimistaInterceptor"/>; marcar <c>Version</c> como modificada, sin más, la renueva.
    /// También la lee la auditoría, que no registra como modificación una comparación.
    /// Vale para un guardado, con todos sus reintentos, y se vacía al terminar, salga bien o mal.
    /// </summary>
    internal HashSet<object> VersionesQueSoloSeComparan { get; } = new(ReferenceEqualityComparer.Instance);

    private HashSet<RegistroAuditoria> AuditoriasPendientesSinDetectarCambios()
    {
        // Sin DetectChanges: una auditoría solo entra por Add, que ya la deja en Added. El guardado detecta después.
        var deteccionAutomatica = ChangeTracker.AutoDetectChangesEnabled;
        ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            return ChangeTracker.Entries<RegistroAuditoria>()
                .Where(e => e.State == EntityState.Added)
                .Select(e => e.Entity)
                .ToHashSet(ReferenceEqualityComparer.Instance as IEqualityComparer<RegistroAuditoria>);
        }
        finally
        {
            ChangeTracker.AutoDetectChangesEnabled = deteccionAutomatica;
        }
    }

    /// <summary>
    /// Cada reintento quita al menos una fila del guardado: el tope solo corta una carrera que se repitiera
    /// sin fin, nunca un guardado legítimo.
    /// </summary>
    private const int MaximoReintentosPorParYaExistente = 3;

    /// <summary>
    /// Nombre exacto del índice único del par en PostgreSQL: el que EF genera, recortado a 63 caracteres con «~»
    /// (migración LineaBaseCompactada).
    /// </summary>
    internal const string IndiceUnicoParAcreditacion = "IX_AcreditacionesDocumentoPlataforma_TenantId_DocumentoId_Cana~";

    /// <summary>
    /// Solo el índice único del par, no cualquier 23505: otra violación de unicidad sigue siendo un error, también la de
    /// una restricción cuyo nombre empiece igual.
    /// </summary>
    internal static bool EsParDeAcreditacionYaExistente(DbUpdateException ex) =>
        ex.InnerException is Npgsql.PostgresException
        {
            SqlState: Npgsql.PostgresErrorCodes.UniqueViolation, ConstraintName: { } restriccion
        }
        && string.Equals(restriccion, IndiceUnicoParAcreditacion, StringComparison.Ordinal);

    /// <summary>Índice único parcial de la Relación Empresarial vigente por par Proveedora × Cliente empresarial.</summary>
    internal const string IndiceUnicoRelacionVigente = "IX_RelacionesEmpresariales_ParActivo";

    /// <summary>Solo el índice único de la relación vigente, no cualquier 23505.</summary>
    internal static bool EsRelacionVigenteYaExistente(DbUpdateException ex) =>
        ex.InnerException is Npgsql.PostgresException
        {
            SqlState: Npgsql.PostgresErrorCodes.UniqueViolation, ConstraintName: IndiceUnicoRelacionVigente
        };

    /// <summary>
    /// Desacopla las Relaciones Empresariales pendientes de alta cuyo par ya está vigente en la base, y las auditorías que el
    /// interceptor construyó en el intento fallido. Con otra relación pendiente enmarcada en la que se quitaría, no se
    /// descarta nada: el choque sigue siendo un error. Devuelve falso si no hay nada que quitar.
    /// </summary>
    private async Task<bool> DescartarRelacionesYaVigentesAsync(
        IReadOnlySet<RegistroAuditoria> auditoriasDelLlamador, CancellationToken cancellationToken)
    {
        var pendientes = ChangeTracker.Entries<RelacionEmpresarial>()
            .Where(e => e.State == EntityState.Added && e.Entity.VigenciaHasta == null)
            .ToList();
        var proveedoraIds = pendientes.Select(e => e.Entity.ProveedoraId).Distinct().ToArray();
        // La que este mismo guardado cierra sigue vigente en la base, pero no sustituye al alta que la releva.
        var cerradasAqui = ChangeTracker.Entries<RelacionEmpresarial>()
            .Where(e => e.State == EntityState.Modified && e.Entity.VigenciaHasta != null)
            .Select(e => e.Entity.Id)
            .ToArray();
        var vigentes = (await RelacionesEmpresariales.AsNoTracking()
                .Where(r => proveedoraIds.Contains(r.ProveedoraId) && r.VigenciaHasta == null && !cerradasAqui.Contains(r.Id))
                .Select(r => new { r.ProveedoraId, r.ClienteId })
                .ToListAsync(cancellationToken))
            .Select(r => (r.ProveedoraId, r.ClienteId))
            .ToHashSet();

        var yaVigentes = pendientes.Where(e => vigentes.Contains((e.Entity.ProveedoraId, e.Entity.ClienteId))).ToList();
        var idsYaVigentes = yaVigentes.Select(e => e.Entity.Id).ToHashSet();
        if (yaVigentes.Count == 0
            || pendientes.Any(e => e.Entity.EnmarcadaEnId is { } marco && idsYaVigentes.Contains(marco)))
            return false;

        DesacoplarParaReintentar(yaVigentes, auditoriasDelLlamador);
        return true;
    }

    private void DesacoplarParaReintentar(IEnumerable<EntityEntry> sobrantes, IReadOnlySet<RegistroAuditoria> auditoriasDelLlamador)
    {
        var auditoriasDelIntento = ChangeTracker.Entries<RegistroAuditoria>()
            .Where(e => e.State == EntityState.Added && !auditoriasDelLlamador.Contains(e.Entity))
            .ToList();
        foreach (var entrada in sobrantes)
            entrada.State = EntityState.Detached;
        foreach (var entrada in auditoriasDelIntento)
            entrada.State = EntityState.Detached;
    }

    /// <summary>
    /// Desacopla las acreditaciones pendientes cuyo par ya está guardado (o, si la base aún no lo deja ver, las que
    /// repiten un par dentro del mismo guardado) y las auditorías que el interceptor construyó en el intento fallido, que el
    /// reintento vuelve a construir para lo que de verdad se guarde; las del llamador se conservan. Con un guardado
    /// dentro de una transacción explícita, EF deshace hasta su punto de guardado automático, así que la transacción
    /// sigue utilizable. Devuelve falso si no hay nada que quitar.
    /// </summary>
    private async Task<bool> DescartarAcreditacionesYaExistentesAsync(
        IReadOnlySet<RegistroAuditoria> auditoriasDelLlamador, CancellationToken cancellationToken)
    {
        var pendientes = ChangeTracker.Entries<AcreditacionDocumentoPlataforma>()
            .Where(e => e.State == EntityState.Added)
            .ToList();
        if (pendientes.Count == 0)
            return false;

        var documentoIds = pendientes.Select(e => e.Entity.DocumentoId).Distinct().ToArray();
        var guardados = (await AcreditacionesDocumentoPlataforma.AsNoTracking()
                .Where(a => documentoIds.Contains(a.DocumentoId))
                .Select(a => new { a.DocumentoId, a.CanalGestionDocumentalId })
                .ToListAsync(cancellationToken))
            .Select(a => (a.DocumentoId, a.CanalGestionDocumentalId))
            .ToHashSet();

        var yaExistentes = pendientes
            .Where(e => guardados.Contains((e.Entity.DocumentoId, e.Entity.CanalGestionDocumentalId)))
            .ToList();
        // Si la base aún no deja ver el par que chocó, solo se quita lo que se repite dentro del propio guardado (se
        // conserva uno por par). Nada más se descarta a ciegas: sin un par identificado, el choque sigue siendo un error.
        if (yaExistentes.Count == 0)
            yaExistentes = pendientes
                .GroupBy(e => (e.Entity.DocumentoId, e.Entity.CanalGestionDocumentalId))
                .SelectMany(g => g.Skip(1))
                .ToList();
        if (yaExistentes.Count == 0)
            return false;

        DesacoplarParaReintentar(yaExistentes, auditoriasDelLlamador);
        return true;
    }

    /// <summary>La identidad única que ya consta en el Tenant propietario, por el nombre exacto del índice; <c>null</c> si es otro fallo.</summary>
    private static IdentidadUnica? IdentidadQueChoca(DbUpdateException ex) =>
        ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation } choque
            ? choque.ConstraintName switch
            {
                "IX_Trabajadores_TenantId_Dni" => IdentidadUnica.DocumentoTrabajador,
                "IX_Vehiculos_TenantId_NumeroPlaca" => IdentidadUnica.MatriculaVehiculo,
                _ => null
            }
            : null;

    private async Task<int> GuardarTraduciendoAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken)
    {
        try
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            ConcurrenciaContexto.DescartarLoteFallido(this);
            throw;
        }
        catch (DbUpdateException ex) when (ex.InnerException is ArchivoSubidoNoDisponibleException noDisponible)
        {
            // Sin el envoltorio de EF: quien captura DbUpdateException espera un choque en la base, y esto no lo es. El lote no
            // puede quedar en el contexto del circuito, o el siguiente guardado volvería a intentarlo.
            ConcurrenciaContexto.DescartarLoteFallido(this);
            throw noDisponible;
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException
        {
            SqlState: Npgsql.PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_Empresas_TenantId_Cif" or "IX_Empresas_TenantId_RazonSocial"
        })
        {
            // Con lotes, EF puede no identificar la entrada exacta que chocó: si Entries no trae
            // ninguna Empresa, se toman todas las Empresas pendientes (cualquiera de ellas pudo chocar).
            var empresasEnConflicto = ex.Entries.Select(e => e.Entity).OfType<Empresa>().ToList();
            if (empresasEnConflicto.Count == 0)
                empresasEnConflicto = ChangeTracker.Entries<Empresa>()
                    .Where(e => e.State is EntityState.Added or EntityState.Modified)
                    .Select(e => e.Entity).ToList();
            var razonSocial = ((Npgsql.PostgresException)ex.InnerException!).ConstraintName == "IX_Empresas_TenantId_RazonSocial";
            var valores = empresasEnConflicto
                .Where(e => razonSocial || e.Cif != null).Select(e => razonSocial ? e.RazonSocial : e.Cif!).Distinct().ToArray();
            // La unidad de escritura fallida no debe reintentarse en un guardado posterior del circuito,
            // ni persistir la auditoría de cambios que la base rechazó.
            ConcurrenciaContexto.DescartarLoteFallido(this);
            throw razonSocial ? new DatoEmpresaDuplicadoException(valores, true, ex) : new CifEmpresaDuplicadoException(valores, ex);
        }
        catch (DbUpdateException ex) when (IdentidadQueChoca(ex) is { } identidad)
        {
            // Igual que con la Empresa: la escritura fallida y su auditoría no se reintentan en un guardado posterior.
            ConcurrenciaContexto.DescartarLoteFallido(this);
            throw new IdentidadDuplicadaException(identidad, ex);
        }
        catch (DbUpdateException ex) when (EsRechazoDelDiaDeLaBaseEnAjustes(ex))
        {
            // Queda en el log lo que antes era un 500: si se repite fuera de la medianoche, el día no es la causa (relojes
            // desviados más de 5 minutos o una regla del disparador que el dominio dejó de reflejar).
            AvisarRechazoDelDiaDeLaBase((Npgsql.PostgresException)ex.InnerException!);
            // Lo que la base rechazó no se reintenta en un guardado posterior del circuito, ni se audita.
            ConcurrenciaContexto.DescartarLoteFallido(this);
            throw new CaeManager.Domain.Inbound.Requisitos.AjusteRechazadoPorElDiaDeLaBaseException(ex);
        }
        catch (DbUpdateException ex) when (VersionLeidaComoPublicadaYaSustituida(ex) is { } versionId)
        {
            // Otra publicación ya sustituyó la versión que este guardado leyó como vigente: es el mismo choque que el token
            // del documento, solo que la base lo detecta antes. En el lote, el UPDATE del documento con el token viejo afecta
            // a cero filas sin error y el servidor sigue con el UPDATE de la versión, cuyo disparador aborta el lote antes de
            // que EF compruebe las filas del primero: sin esta traducción, el perdedor de la carrera recibía un 500.
            // Queda en el log: si se repite sin publicaciones simultáneas, la causa es otra escritura que el dominio no hace hoy.
            AvisarVersionYaSustituida((Npgsql.PostgresException)ex.InnerException!, versionId);
            ConcurrenciaContexto.DescartarLoteFallido(this);
            throw new DbUpdateConcurrencyException(
                "La versión vigente de la Información del Centro ya la sustituyó otra publicación.", ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException
        {
            SqlState: Npgsql.PostgresErrorCodes.CheckViolation, ConstraintName: "CK_Documentos_OriginalValidado"
        })
        {
            ConcurrenciaContexto.DescartarLoteFallido(this);
            throw new DocumentoValidadoException(ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException
        {
            ConstraintName: "CK_EvidenciasInbound_OrigenNoDisponible"
        })
        {
            // Entre la comprobación del Command y este guardado, el Tenant TEC sustituyó el original o dejó de ser legible (se
            // revocó la lectura, se retiró la asignación o cambió el día): es un choque con otra escritura, no un 500.
            ConcurrenciaContexto.DescartarLoteFallido(this);
            throw new DbUpdateConcurrencyException("El documento de origen cambió antes de aceptar su evidencia.", ex);
        }
        catch (DbUpdateException ex) when (RechazoDelPerfilTrabajador(ex) is { } motivo)
        {
            // Lo que la base rechazó no se reintenta en un guardado posterior del circuito, ni se audita.
            ConcurrenciaContexto.DescartarLoteFallido(this);
            throw new CaeManager.Domain.Inbound.PerfilesTrabajador.PerfilTrabajadorRechazadoPorLaBaseException(motivo, ex);
        }
        catch (DbUpdateException ex) when (RechazoTemporalDeContrato(ex) is { } temporal)
        {
            // SQL02 y SQL07: lo que la base rechazó con su reloj no se reintenta en un guardado posterior del circuito, ni se audita.
            AvisarRechazoTemporalDeContrato((Npgsql.PostgresException)ex.InnerException!, temporal.Rechazo, temporal.FilaId);
            ConcurrenciaContexto.DescartarLoteFallido(this);
            throw new CaeManager.Domain.Inbound.ContratosAcceso.EscrituraRechazadaPorElRelojDeLaBaseException(
                temporal.Rechazo, temporal.FilaId, ex);
        }
    }

    /// <summary>
    /// Solo el <c>check_violation</c> (23514) de los dos disparadores de <c>PerfilesTrabajador</c>, por el nombre de restricción
    /// que declaran (migraciones <c>AnadePerfilTrabajador</c> y <c>AnadeVigenciaPerfilTrabajador</c>). El CHECK del convenio es
    /// otro nombre y sigue siendo un error.
    /// </summary>
    internal static CaeManager.Domain.Inbound.PerfilesTrabajador.MotivoRechazoPerfilTrabajador? RechazoDelPerfilTrabajador(DbUpdateException ex) =>
        ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.CheckViolation } postgres
            ? postgres.ConstraintName switch
            {
                "TR_PerfilesTrabajador_VersionEmpezadaNoCambia" =>
                    CaeManager.Domain.Inbound.PerfilesTrabajador.MotivoRechazoPerfilTrabajador.VersionEmpezada,
                "TR_PerfilesTrabajador_TrabajadorNoAnonimizado" =>
                    CaeManager.Domain.Inbound.PerfilesTrabajador.MotivoRechazoPerfilTrabajador.TrabajadorAnonimizado,
                _ => null,
            }
            : null;

    private void AvisarRechazoDelDiaDeLaBase(Npgsql.PostgresException rechazo)
    {
        var servicios = ((Microsoft.EntityFrameworkCore.Infrastructure.IInfrastructure<IServiceProvider>)this).Instance;
        if (servicios.GetService(typeof(Microsoft.Extensions.Logging.ILoggerFactory)) is not Microsoft.Extensions.Logging.ILoggerFactory fabrica)
            return;
        Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(
            Microsoft.Extensions.Logging.LoggerFactoryExtensions.CreateLogger<CaeManagerDbContext>(fabrica),
            "La base rechazó un ajuste de requisito con su día de negocio ({Mensaje}; {Contexto}); se responde DiaCambiado.",
            rechazo.MessageText, rechazo.Where);
    }

    /// <summary>
    /// Solo campos explícitos (revisión Codex de la #543): el código, la restricción y la versión. Ni el mensaje completo ni
    /// el contexto de PL/pgSQL, para que el registro no dependa de lo que el disparador o el servidor añadan mañana.
    /// </summary>
    private void AvisarVersionYaSustituida(Npgsql.PostgresException rechazo, Guid versionId)
    {
        var servicios = ((Microsoft.EntityFrameworkCore.Infrastructure.IInfrastructure<IServiceProvider>)this).Instance;
        if (servicios.GetService(typeof(Microsoft.Extensions.Logging.ILoggerFactory)) is not Microsoft.Extensions.Logging.ILoggerFactory fabrica)
            return;
        Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(
            Microsoft.Extensions.Logging.LoggerFactoryExtensions.CreateLogger<CaeManagerDbContext>(fabrica),
            "La base rechazó sustituir una versión de la Información del Centro ya sustituida (SQLSTATE {CodigoSql}, restricción {Restriccion}, versión {VersionId}); se responde Concurrencia.Conflicto.",
            rechazo.SqlState, rechazo.ConstraintName, versionId);
    }

    /// <summary>Función del disparador <c>TR_AjustesRequisitoContrato_RetirarConFecha</c> (migración <c>RetirarConFechaAjustesYActividadesContrato</c>).</summary>
    internal const string FuncionRetirarConFechaDeAjustes = "ajuste_requisito_contrato_retirar_con_fecha";

    /// <summary>
    /// Solo el <c>check_violation</c> (23514) que lanza la función del disparador de «retirar con fecha» de los ajustes, que
    /// decide con su propio día de Madrid: se reconoce por su contexto de PL/pgSQL (<see cref="Npgsql.PostgresException.Where"/>
    /// nombra la función), no por el texto del mensaje, como en <c>TenantTecDeReferenciaElegibleEnBase</c>. Un 23514 de una
    /// restricción CHECK de la misma tabla no lleva ese contexto y sigue siendo un error, igual que cualquier otro 23514.
    /// </summary>
    internal static bool EsRechazoDelDiaDeLaBaseEnAjustes(DbUpdateException ex) =>
        ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.CheckViolation, Where: { } donde }
        && donde.Contains("PL/pgSQL function", StringComparison.Ordinal)
        && donde.Contains($"{FuncionRetirarConFechaDeAjustes}(", StringComparison.Ordinal);

    /// <summary>
    /// Disparador <c>TR_VersionesInformacionCentro_SustitucionIrreversible</c> (migración <c>AnadeInformacionCentroConAcuse</c>),
    /// que lanza su rechazo con este nombre como restricción.
    /// </summary>
    internal const string DisparadorSustitucionIrreversibleInformacionCentro = "TR_VersionesInformacionCentro_SustitucionIrreversible";

    /// <summary>Función de ese disparador.</summary>
    internal const string FuncionSustitucionIrreversibleInformacionCentro = "version_informacion_centro_sustitucion_irreversible";

    /// <summary>
    /// Texto del <c>RAISE</c> de esa función, antes y después del identificador de la versión. Es nuestro, no del servidor:
    /// <c>lc_messages</c> traduce los mensajes de PostgreSQL y el contexto de PL/pgSQL (<c>Where</c>), pero no el texto de un
    /// <c>RAISE</c>. <c>SustitucionVersionInformacionCentroYaSustituidaTests</c> comprueba que coincide con la migración.
    /// </summary>
    internal const string PrefijoRechazoVersionYaSustituida = "La versión ";

    /// <inheritdoc cref="PrefijoRechazoVersionYaSustituida"/>
    internal const string SufijoRechazoVersionYaSustituida =
        " de la Información del Centro ya está sustituida: ni vuelve a publicarse ni cambia su sustitución.";

    /// <summary>
    /// La versión del <c>check_violation</c> (23514) del disparador de sustitución irreversible de las versiones de la
    /// Información del Centro, o null si el rechazo es otro. Exige su nombre exacto como restricción y el texto propio de su
    /// <c>RAISE</c> con un identificador de versión; no mira el contexto de PL/pgSQL, que depende del idioma del servidor. Un
    /// 23514 de una restricción CHECK de la tabla, otro mensaje o cualquier otro código no dan versión.
    /// </summary>
    internal static Guid? VersionDelRechazoDeSustitucion(DbUpdateException ex) =>
        ex.InnerException is Npgsql.PostgresException
        {
            SqlState: Npgsql.PostgresErrorCodes.CheckViolation, ConstraintName: { } restriccion, MessageText: { } mensaje
        }
        && string.Equals(restriccion, DisparadorSustitucionIrreversibleInformacionCentro, StringComparison.Ordinal)
        && mensaje.Length > PrefijoRechazoVersionYaSustituida.Length + SufijoRechazoVersionYaSustituida.Length
        && mensaje.StartsWith(PrefijoRechazoVersionYaSustituida, StringComparison.Ordinal)
        && mensaje.EndsWith(SufijoRechazoVersionYaSustituida, StringComparison.Ordinal)
        && Guid.TryParseExact(
            mensaje[PrefijoRechazoVersionYaSustituida.Length..^SufijoRechazoVersionYaSustituida.Length], "D", out var version)
            ? version
            : null;

    /// <summary>
    /// El disparador rechaza con el mismo código, restricción y texto tres infracciones: sustituir otra vez una versión ya
    /// sustituida, reactivarla y cambiar su fecha de sustitución. Solo la primera es la carrera de dos publicaciones, y la
    /// distingue lo que este lote quería hacer, no la base: la entrada de esa versión pasa de <c>Publicada</c> (lo que se leyó)
    /// a <c>Sustituida</c>. Reactivar o cambiar la fecha parten de una versión que el lote leyó ya sustituida (revisión Codex
    /// de la #543), y siguen siendo un error.
    /// </summary>
    internal static bool SustituyeUnaVersionLeidaComoPublicada(
        Microsoft.EntityFrameworkCore.ChangeTracking.ChangeTracker rastreo, Guid versionId) =>
        rastreo.Entries<CaeManager.Domain.Inbound.InformacionCentro.VersionInformacionCentro>().Any(e =>
            e.State == EntityState.Modified
            && e.Entity.Id == versionId
            && e.Property(v => v.Estado).OriginalValue == CaeManager.Domain.Inbound.InformacionCentro.EstadoVersionInformacionCentro.Publicada
            && e.Property(v => v.Estado).CurrentValue == CaeManager.Domain.Inbound.InformacionCentro.EstadoVersionInformacionCentro.Sustituida);

    /// <summary>
    /// La versión que este guardado leyó como vigente y que otra publicación ya sustituyó, o null si el rechazo es otro:
    /// <c>GuardarTraduciendoAsync</c> lo traduce al conflicto de concurrencia.
    /// </summary>
    internal Guid? VersionLeidaComoPublicadaYaSustituida(DbUpdateException ex) =>
        VersionDelRechazoDeSustitucion(ex) is { } version && SustituyeUnaVersionLeidaComoPublicada(ChangeTracker, version)
            ? version
            : null;

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        try
        {
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }
        catch (DbUpdateConcurrencyException)
        {
            ConcurrenciaContexto.DescartarLoteFallido(this);
            throw;
        }
        finally
        {
            VersionesQueSoloSeComparan.Clear();
        }
    }

    internal static Guid[] EvidenciasConfirmadasParaCaducidades(Guid[] evidencias, DateOnly dia) =>
        throw new InvalidOperationException("La confirmación para caducidades solo se comprueba en PostgreSQL.");

    internal static bool TrabajadorAsignadoAlContrato(Guid contratoId, Guid trabajadorId) =>
        throw new InvalidOperationException("La asignación del Trabajador solo se comprueba en PostgreSQL.");

    internal static DateTime? CierreReservaSombra(Guid observacionId) =>
        throw new InvalidOperationException("El cierre de la reserva de sombra solo se comprueba en PostgreSQL.");

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.ApplyConfigurationsFromAssembly(typeof(CaeManagerDbContext).Assembly);
        builder.MapearTextoDeBusqueda();
        builder.MapearAmparoDeOrigen();
        builder.MapearAmparoInbound();
        FuncionesLecturaDocumentalInbound.MapearLecturaDocumentalInbound(builder);
        LectorIndiceInboundEnBase.Mapear(builder);
        MapearCatalogoDeDisparadores(builder);
        LectorVeredictosTecEnBase.Mapear(builder);
        MapearPerfilesAsignados(builder);
        builder.Entity<RevisionDeIdentidad>().HasNoKey().ToView("ColaRevisionIdentidad", "public");
        MapearAccesoPorParticipacion(builder);
        builder.HasDbFunction(() => TestigoRevisionDiferida(default)).HasSchema("public").HasName("testigo_revision_diferida");
        builder.HasDbFunction(() => ContadorAsignacionesPendientesTceEnBase.Pendientes(default!))
            .HasSchema("public").HasName("app_inbound_tce_asignaciones_pendientes");
        builder.HasDbFunction(() => EvidenciasConfirmadasParaCaducidades(default!, default))
            .HasSchema("public").HasName("app_inbound_evidencias_confirmadas_para_caducidades");
        builder.HasDbFunction(() => TrabajadorAsignadoAlContrato(default, default))
            .HasSchema("public").HasName("app_inbound_tce_trabajador_asignado");
        builder.HasDbFunction(() => CierreReservaSombra(default))
            .HasSchema("public").HasName("app_inbound_cierre_reserva_sombra");

        builder.Entity<EnvioReclamacion>().Property(e => e.ContenidoInicial)
            .HasConversion(
                contenido => contenido == null ? null : _protectorReclamacion.Protect(
                    System.Text.Json.JsonSerializer.Serialize(contenido, (System.Text.Json.JsonSerializerOptions?)null)),
                valor => valor == null ? null : System.Text.Json.JsonSerializer.Deserialize<ContenidoReclamacion>(
                    _protectorReclamacion.Unprotect(valor), (System.Text.Json.JsonSerializerOptions?)null));

        // Cifrado en reposo de credenciales de plataformas externas (ver Project-Hydra-Negocio/tecnico/ARCHITECTURE.md, "Datos sensibles").
        var conversorCredenciales = new ValueConverter<string?, string?>(
            valorPlano => valorPlano == null ? null : _protectorCredenciales.Protect(valorPlano),
            valorCifrado => valorCifrado == null ? null : _protectorCredenciales.Unprotect(valorCifrado));

        builder.Entity<CanalGestionDocumental>().Property(c => c.Usuario).HasConversion(conversorCredenciales);
        builder.Entity<CanalGestionDocumental>().Property(c => c.Contrasena).HasConversion(conversorCredenciales);

        var conversorCredencialesEmpresa = new ValueConverter<string?, string?>(
            valorPlano => valorPlano == null ? null : _protectorCredencialesEmpresa.Protect(valorPlano),
            valorCifrado => valorCifrado == null ? null : _protectorCredencialesEmpresa.Unprotect(valorCifrado));

        builder.Entity<CredencialAccesoEmpresa>().Property(c => c.Usuario).HasConversion(conversorCredencialesEmpresa);
        builder.Entity<CredencialAccesoEmpresa>().Property(c => c.Contrasena).HasConversion(conversorCredencialesEmpresa);

        var conversorAccesosPlataformaCae = new ValueConverter<string?, string?>(
            valorPlano => valorPlano == null ? null : _protectorAccesosPlataformaCae.Protect(valorPlano),
            valorCifrado => valorCifrado == null ? null : _protectorAccesosPlataformaCae.Unprotect(valorCifrado));

        builder.Entity<AccesoPlataformaCaeEmpresa>().Property(a => a.Usuario).HasConversion(conversorAccesosPlataformaCae);
        builder.Entity<AccesoPlataformaCaeEmpresa>().Property(a => a.Contrasena).HasConversion(conversorAccesosPlataformaCae);

        var conversorCredencialesSubcontrata = new ValueConverter<string?, string?>(
            valorPlano => valorPlano == null ? null : _protectorCredencialesSubcontrata.Protect(valorPlano),
            valorCifrado => valorCifrado == null ? null : _protectorCredencialesSubcontrata.Unprotect(valorCifrado));

        builder.Entity<CredencialAccesoSubcontrata>().Property(c => c.Usuario).HasConversion(conversorCredencialesSubcontrata);
        builder.Entity<CredencialAccesoSubcontrata>().Property(c => c.Contrasena).HasConversion(conversorCredencialesSubcontrata);

        // Un mismo protector para las dos: RefreshToken y ClientState viven
        // bajo el mismo agregado (ConexionIntegracion) — mismo criterio que
        // PlataformaAcceso, compartido entre varias entidades relacionadas.
        var conversorCredencialesIntegracion = new ValueConverter<string, string>(
            valorPlano => _protectorCredencialesIntegracion.Protect(valorPlano),
            valorCifrado => _protectorCredencialesIntegracion.Unprotect(valorCifrado));

        builder.Entity<CredencialIntegracion>().Property(c => c.RefreshToken).HasConversion(conversorCredencialesIntegracion);
        builder.Entity<SuscripcionWebhook>().Property(s => s.ClientState).HasConversion(conversorCredencialesIntegracion);
        // El System User token de WhatsApp vive bajo el mismo agregado
        // (LineaWhatsApp es satélite de ConexionIntegracion) — mismo
        // protector, mismo criterio que RefreshToken/ClientState.
        builder.Entity<LineaWhatsApp>().Property(l => l.TokenAcceso).HasConversion(conversorCredencialesIntegracion);

        // Protector propio: la credencial de API de un acuerdo con una plataforma CAE de terceros.
        var conversorCredencialesConexionPlataformaCae = new ValueConverter<string, string>(
            valorPlano => _protectorCredencialesConexionPlataformaCae.Protect(valorPlano),
            valorCifrado => _protectorCredencialesConexionPlataformaCae.Unprotect(valorCifrado));

        builder.Entity<CredencialConexionPlataformaCae>().Property(c => c.SecretoApi).HasConversion(conversorCredencialesConexionPlataformaCae);

        // Payload crudo de webhook cifrado en reposo (auditoría módulo 6):
        // compatibilidad con lo ya escrito antes de este cambio, mismo
        // criterio que DiskFileStorageService.AbrirAsync — un valor que no
        // descifra con este protector es un payload legado guardado en
        // claro, se sirve tal cual en vez de romper la lectura.
        var conversorPayloadWebhook = new ValueConverter<string, string>(
            valorPlano => _protectorPayloadWebhook.Protect(valorPlano),
            valorCifrado => DescifrarPayloadWebhookConCompatibilidadLegado(valorCifrado));

        builder.Entity<EventoWebhook>().Property(e => e.PayloadCrudo).HasConversion(conversorPayloadWebhook);

        // Caché del access token (auditoría módulo 6) — mismo protector,
        // pero nullable (null hasta el primer refresco, a diferencia de
        // RefreshToken que siempre existe desde el alta).
        var conversorCredencialesIntegracionNullable = new ValueConverter<string?, string?>(
            valorPlano => valorPlano == null ? null : _protectorCredencialesIntegracion.Protect(valorPlano),
            valorCifrado => valorCifrado == null ? null : _protectorCredencialesIntegracion.Unprotect(valorCifrado));

        builder.Entity<CredencialIntegracion>().Property(c => c.AccessToken).HasConversion(conversorCredencialesIntegracionNullable);

        builder.Entity<IdentityRole<Guid>>().HasData(IdentityRoleSeedData.Filas());

        // Filtro global de aislamiento por tenant, aplicado por reflexión
        // sobre el modelo (P2 #27 de Project-Hydra-Negocio/MATURITY_REVIEW.md — ver
        // Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 4.2). Antes eran ~40 líneas de
        // HasQueryFilter enumeradas a mano, una trampa ya demostrada dos
        // veces: TarifaCliente y AprobacionDocumento se quedaron sin filtro
        // porque alguien olvidó su línea (hallazgos A-1 y M-1 de
        // Project-Hydra-Negocio/seguridad/INFORME-AUDITORIA-TECNICA.md). Recorrer el modelo en
        // busca de EntidadConTenant — mismo patrón que ya usaba el bucle de
        // Version de aquí abajo — hace estructuralmente imposible que una
        // entidad nueva se quede fuera: basta con heredar de
        // EntidadConTenant, no hay una segunda línea que recordar añadir.
        // Los agregados con soft delete (EntidadBase) combinan ambos
        // filtros; el resto (tablas de unión/satélite) solo lleva el de
        // tenant. AislamientoPorAgregadoTests sigue cubriendo el
        // comportamiento por agregado; ModeloTenantTests verifica que
        // ninguna EntidadConTenant se quede sin filtro en el modelo, sea
        // cual sea la forma en que se aplique.
        //
        // EF Core solo admite un filtro (sin nombre) por entidad — igual que
        // antes, este es el único sitio del código que llama a
        // SetQueryFilter, para que un HasQueryFilter futuro en otro lugar no
        // lo reemplace en silencio sin que nadie lo note.
        //
        // AspNetUsers queda deliberadamente sin filtro (no hereda de
        // EntidadConTenant) — el login necesita poder resolver el usuario
        // (y por tanto su tenant) antes de conocerlo, ver
        // TenantClaimsPrincipalFactory. Sí tiene RLS en PostgreSQL (P1-M1,
        // migración RlsAspNetUsers): el login la atraviesa por
        // AmbitoIdentificacionSinTenant, no por este filtro. Tenant, DelegacionTenant,
        // AsignacionOperadorDelegado, ProveedorPlataformaCae,
        // DominioProveedorPlataformaCae y las tres tablas del plano de
        // privilegio de plataforma (ConcesionPrivilegio, SesionPrivilegiada,
        // TenantAlcanzadoPorConcesion) tampoco heredan de EntidadConTenant: son
        // catálogos globales por diseño (Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 7-8 y ADR-011
        // § 8), no un olvido. Sin filtro de EF no quiere decir sin RLS: DelegacionTenant
        // la lleva por sus dos extremos (migración ProtegeDelegacionesTenantConRls), y
        // AsignacionOperadorDelegado por los de su delegación
        // (migración ProtegeAsignacionesOperadorDelegadoConRls).
        //
        // El filtro de cada entidad se construye con un método genérico real
        // (AplicarFiltroTenant/ConSoftDelete), invocado por reflexión — nunca
        // con Expression.Constant(tenantActual). Una lambda C# escrita a mano
        // que referencia "tenantActual" cierra sobre el campo de ESTA
        // instancia de DbContext, y EF Core reconoce ese patrón para
        // revincular el filtro contra la instancia real en cada consulta.
        // Expression.Constant(tenantActual), en cambio, hornea la instancia
        // de ITenantActual de la primera vez que se construyó el modelo como
        // constante del modelo cacheado (por tipo de DbContext, no por
        // instancia) — todo DbContext posterior, con un tenant scoped
        // distinto, seguiría evaluando contra ese ITenantActual congelado.
        // Regresión real encontrada en auditoría de PR #49 (43/53 tests de
        // AislamientoPorAgregadoTests fallando), confirmada reproduciendo el
        // fallo. La reflexión aquí solo elige a qué método genérico llamar
        // por cada tipo — el árbol de expresión en sí lo construye el
        // compilador de C#, no código manual.
        foreach (var tipoEntidadTenant in builder.Model.GetEntityTypes()
                     .Where(t => typeof(EntidadConTenant).IsAssignableFrom(t.ClrType)))
        {
            var metodo = (typeof(EntidadBase).IsAssignableFrom(tipoEntidadTenant.ClrType)
                    ? MetodoAplicarFiltroTenantConSoftDelete
                    : MetodoAplicarFiltroTenant)
                .MakeGenericMethod(tipoEntidadTenant.ClrType);

            metodo.Invoke(this, [builder]);
        }

        // Concurrencia optimista sobre todo agregado con ciclo de vida
        // propio. Se recorre el modelo en vez de enumerar las 15 entidades
        // una a una a propósito: así una entidad nueva que herede de
        // EntidadBase queda protegida sin que nadie tenga que acordarse —
        // justo lo contrario de lo que pasó con los filtros globales, donde
        // olvidar una línea costó el hallazgo A-1.
        //
        // El criterio es IVersionable y no EntidadBase desde que existen los
        // catálogos globales de asignación operativa: esos no pueden heredar de
        // EntidadBase (no pertenecen a un tenant) pero sí necesitan el token —
        // sus transiciones de estado las hacen a la vez administradores y el job
        // de expiración de vigencias, y los índices únicos parciales solo cubren
        // las altas, no los UPDATE. EntidadBase implementa IVersionable, así que
        // el conjunto cubierto es un superconjunto del anterior: ninguna entidad
        // pierde protección con este cambio.
        //
        // El valor lo renueva ConcurrenciaOptimistaInterceptor en cada
        // modificación; marcar la propiedad aquí es lo que hace que EF la
        // incluya en el WHERE del UPDATE.
        foreach (var tipoEntidad in builder.Model.GetEntityTypes()
                     .Where(t => typeof(IVersionable).IsAssignableFrom(t.ClrType)))
        {
            builder.Entity(tipoEntidad.ClrType)
                .Property(nameof(IVersionable.Version))
                .IsConcurrencyToken();
        }
    }
}
