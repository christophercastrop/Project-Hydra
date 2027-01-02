using CaeManager.Domain.Common;
using CaeManager.Application.Bandeja.Queries.ObtenerBandejaGestor;
using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Bandeja;

/// <summary>
/// Comprueba que <c>ObtenerBandejaGestorQuery</c> compone sus fuentes vía <see cref="IMediator"/>
/// con <c>AddApplication()</c> y PostgreSQL. Las sugerencias de Visita conservan la visibilidad
/// de la conversación de origen además del filtro de cartera de Centros.
/// </summary>
public class ObtenerBandejaGestorQueryComposicionTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _usuarioId = Guid.NewGuid();
    private CaeManagerDbContext _dbContext = null!;
    private ServiceProvider _servicios = null!;
    private Centro _centro = null!;

    public async Task InitializeAsync()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        _dbContext = new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
        await _dbContext.Database.MigrateAsync();

        var servicios = new ServiceCollection();
        servicios.AddApplication();
        servicios.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        servicios.AddSingleton<ITenantActual>(tenantActual);
        servicios.AddSingleton<IUnitOfWork>(_dbContext);
        // GateComercialTenantBehavior (Horizonte 1.7) es un IPipelineBehavior
        // global — cualquier despacho por IMediator, incluida una Query, lo
        // construye, así que este contenedor mínimo necesita la interfaz
        // aunque el propio comportamiento no toque nada para una Query.
        servicios.AddSingleton<CaeManager.Application.Tenants.ITenantsQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Empresas.IEmpresasQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Proyectos.IProyectosQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Proyectos.IRequisitosEventoQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Centros.ICentrosQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.EstadoMaterializado.IEstadoMaterializadoQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.EstadoMaterializado.Frescura.ILectorVersionEstadoTenant>(new CaeManager.Infrastructure.EstadoMaterializado.LectorVersionEstadoTenant(_dbContext));
        servicios.AddSingleton<CaeManager.Application.Trabajadores.ITrabajadoresQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.TiposDocumento.ITiposDocumentoQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Documentos.IDocumentosQueryContext>(_dbContext);
        // ObtenerRevisionesIaPendientesQuery ahora proyecta el número de
        // páginas desde la AuditoriaExtraccionIa vinculada expresamente a
        // cada revisión (ver ObtenerRevisionesIaPendientesQueryHandler).
        servicios.AddSingleton<CaeManager.Application.DocumentosIa.IDocumentosIaQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Asignaciones.IAsignacionesQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Configuracion.IConfiguracionQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Visitas.IVisitasQueryContext>(_dbContext);
        servicios.AddSingleton<CaeManager.Application.Comunicaciones.IComunicacionesQueryContext>(_dbContext);
        // Las sugerencias de Visita comprueban la conexión del buzón de origen.
        servicios.AddSingleton<CaeManager.Application.Integraciones.IIntegracionesQueryContext>(_dbContext);
        // ObtenerBandejaGestorQuery hace fan-out también a
        // ObtenerAcreditacionesPorProveedorQuery ("Subir a [Plataforma]").
        servicios.AddSingleton<CaeManager.Application.Integraciones.IProveedoresPlataformaCaeQueryContext>(_dbContext);
        servicios.AddSingleton<IAlcanceDatosService>(new AlcanceDatosServiceFalso());
        servicios.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso(_usuarioId, tenantOrigenId: _tenant));
        _servicios = servicios.BuildServiceProvider();

        var cliente = Empresa.CrearComoCliente("Bandeja Composición S.L.", "B12345674", false, null, null);
        var empresa = new Empresa("Empresa Bandeja S.L.", "B87654323");
        _dbContext.Empresas.Add(cliente);
        _dbContext.Empresas.Add(empresa);
        _dbContext.ParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 15));
        await _dbContext.SaveChangesAsync();

        var centro = _centro = new Centro(cliente.Id, empresa.Id, "Centro de la bandeja");
        _dbContext.Centros.Add(centro);

        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Bandeja", "Trabajador", "77189989B");
        _dbContext.Trabajadores.Add(trabajador);

        var tipoObligatorio = new TipoDocumento("Apto médico", 12, true, 1, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
        var tipoBloqueante = new TipoDocumento("PSS firmado", null, false, 2, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.No);
        _dbContext.TiposDocumento.Add(tipoObligatorio);
        _dbContext.TiposDocumento.Add(tipoBloqueante);
        await _dbContext.SaveChangesAsync();

        // Faltante: asignación activa a un tipo obligatorio sin ningún Documento.
        _dbContext.Asignaciones.Add(new Asignacion(trabajador.Id, centro.Id, DiaDeNegocio.Hoy()));

        // Requisito bloqueante sin cumplir — TipoDocumentoCentro.BloqueaAcceso=true
        // sin ningún Documento Vigente del trabajador (Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.4).
        // No obligatorio globalmente (requerido: RequisitoDocumental.No), pero Incluido=true aquí
        // lo hace también "aplicar" (y por tanto Faltante en Alertas) en este Centro.
        _dbContext.TiposDocumentoCentros.Add(new TipoDocumentoCentro(tipoBloqueante.Id, centro.Id, incluido: true, bloqueaAcceso: true));

        // Fase F: Visita confirmada dentro de la ventana crítica (mañana).
        var manana = DiaDeNegocio.Hoy().AddDays(1);
        _dbContext.Visitas.Add(new Visita(centro.Id, manana, manana, notas: null));

        // Fase F: sugerencia de visita sorpresa sin resolver, mismo día.
        var conversacion = new Conversacion("Solicitud urgente de entrada");
        _dbContext.Conversaciones.Add(conversacion);
        await _dbContext.SaveChangesAsync();
        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "Necesitamos entrar hoy mismo");
        await _dbContext.SaveChangesAsync();
        _dbContext.SugerenciasVisitaCorreo.Add(new SugerenciaVisitaCorreo(mensaje.Id, centro.Id, null, null, "Pide entrar hoy mismo", 90, 90, 0));

        await _dbContext.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        _servicios.Dispose();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
        await _dbContext.DisposeAsync();
    }

    [Fact]
    public async Task Compone_faltantes_requisitos_visitas_urgentes_y_sugerencias_en_una_sola_cola_priorizada()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediator = _servicios.GetRequiredService<IMediator>();

        var resultado = await mediator.Send(new ObtenerBandejaGestorQuery());

        // El tipo bloqueante (PSS firmado) es también Faltante en Alertas — no
        // obligatorio globalmente, pero Incluido=true en este Centro lo hace
        // aplicar igual (ResolucionTipoDocumentoCentro) — de ahí dos Faltante.
        // El requisito bloqueante pendiente va el primero: lo que bloquea el
        // acceso precede a todo lo demás (decisión 9 del propietario, 2026-10-03).
        resultado.Select(i => i.Tipo).Should().ContainInOrder(
            TipoItemBandeja.RequisitoPendiente,
            TipoItemBandeja.SugerenciaVisitaUrgente,
            TipoItemBandeja.Faltante,
            TipoItemBandeja.VisitaUrgente);
        resultado[0].Tipo.Should().Be(TipoItemBandeja.RequisitoPendiente);

        resultado.Should().HaveCount(5);
        resultado.Count(i => i.Tipo == TipoItemBandeja.Faltante).Should().Be(2);
        resultado.Should().ContainSingle(i => i.Tipo == TipoItemBandeja.RequisitoPendiente);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Solo_el_Gestor_CAE_propietario_del_buzon_personal_ve_su_sugerencia_de_Visita(bool buzonPropio)
    {
        using var reloj = RelojDePrueba.FijarDia();
        var buzon = new ConexionIntegracion("personal@ejemplo.test", "Buzón personal",
            gestorPropietarioId: buzonPropio ? _usuarioId : Guid.NewGuid());
        var conversacion = new Conversacion("Solicitud de entrada", clienteId: _centro.ClienteId);
        conversacion.AsociarConexion(buzon.Id, "solicitud-del-buzon-personal");
        _dbContext.ConexionesIntegracion.Add(buzon);
        _dbContext.Conversaciones.Add(conversacion);
        await _dbContext.SaveChangesAsync();

        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "cliente@ejemplo.com", "Necesitamos entrar hoy mismo");
        await _dbContext.SaveChangesAsync();
        var sugerencia = new SugerenciaVisitaCorreo(mensaje.Id, _centro.Id, null, null, "Pide entrar hoy mismo", 90, 90, 0);
        _dbContext.SugerenciasVisitaCorreo.Add(sugerencia);
        await _dbContext.SaveChangesAsync();

        var resultado = await _servicios.GetRequiredService<IMediator>().Send(new ObtenerBandejaGestorQuery());

        var sugerenciasUrgentes = resultado.Where(i => i.Tipo == TipoItemBandeja.SugerenciaVisitaUrgente);
        sugerenciasUrgentes.Should().Contain(i => i.SugerenciaVisitaId != sugerencia.Id);
        sugerenciasUrgentes.Count(i => i.SugerenciaVisitaId == sugerencia.Id).Should().Be(buzonPropio ? 1 : 0);
    }

    /// <summary>
    /// El aviso de la vigilancia enlaza a esta cola y recorre todas las candidatas: la cola tampoco puede
    /// quedarse con una página, ni con las Visitas en curso, que van delante por fecha y no son urgentes.
    /// </summary>
    [Fact]
    public async Task Ensena_las_Visitas_urgentes_de_mas_de_una_pagina_con_mas_de_una_pagina_en_curso()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var tamanoPagina = GestionesUrgentesDeVisita.ConsultaCandidatas().TamanoPagina;
        var hoy = DiaDeNegocio.Hoy();
        var manana = hoy.AddDays(1);
        for (var i = 0; i < tamanoPagina + 1; i++)
        {
            _dbContext.Visitas.Add(new Visita(_centro.Id, hoy.AddDays(-1), manana, notas: null));
            _dbContext.Visitas.Add(new Visita(_centro.Id, manana, manana, notas: null));
        }
        await _dbContext.SaveChangesAsync();

        var resultado = await _servicios.GetRequiredService<IMediator>().Send(new ObtenerBandejaGestorQuery());

        // Una más que las añadidas: la Visita urgente de la siembra de la clase.
        resultado.Count(i => i.Tipo == TipoItemBandeja.VisitaUrgente).Should().Be(tamanoPagina + 2);
    }
}
