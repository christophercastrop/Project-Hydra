using CaeManager.Application.Alertas;
using CaeManager.Application.Alertas.Queries.ObtenerAlertas;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Bandeja.Queries.ObtenerBandejaGestor;
using CaeManager.Application.Bandeja.Queries.ObtenerMiTrabajoAgregado;
using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionBloqueantePendiente;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerSugerenciasVisitaCorreoPendientes;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesPorProveedor;
using CaeManager.Application.Documentos.Queries.ObtenerRevisionesIaPendientes;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerDeteccionesPendientes;
using CaeManager.Application.Visitas.Queries.ObtenerVisitas;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Application.Tests.Bandeja;

/// <summary>
/// Mi trabajo de una cartera con varios Tenants: el vencimiento que adelanta un Centro de Trabajo sale solo de los Centros visibles
/// en el Tenant propietario de cada fila. Los datos de los dos Tenants están juntos a propósito, sin el filtro de Tenant de la base
/// de datos: así lo único que los separa es el alcance que se resuelve para cada uno, que es lo que se prueba.
/// </summary>
public class MiTrabajoConVencimientoDelCentroPorTenantTests
{
    // Cuatro años justos: sumar 48 meses devuelve siempre el mismo día, también un 29 de febrero.
    private const int Meses = 48;
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();
    private static readonly Guid TenantNorte = Guid.NewGuid();
    private static readonly Guid TenantSur = Guid.NewGuid();

    private readonly ConfiguracionQueryContextFalso _configuracion = new();
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly AsignacionesQueryContextFalso _asignaciones = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly TipoDocumento _tipo = new("Formación PRL", 12, true, 0, AmbitoAplicacion.Trabajador);

    public MiTrabajoConVencimientoDelCentroPorTenantTests()
    {
        _configuracion.ListaParametrosSistema.Add(new ParametroSistema(30, 7));
        _tipos.ListaTiposDocumento.Add(_tipo);
    }

    [Fact]
    public async Task Cada_Tenant_usa_solo_sus_Centros_visibles_sin_mezclar_nombres_ni_fechas()
    {
        var (norte, documentoNorte) = Trabajador("Montajes Norte", "60005301A", Hoy.AddDays(3));
        var (sur, documentoSur) = Trabajador("Montajes Sur", "60005302G", Hoy.AddDays(5));
        var plantaNorte = Centro("Planta Norte", Meses, norte);
        var almacenSur = Centro("Almacén Sur", Meses, sur);
        // Los dos adelantarían más todavía: uno no está en la cartera y el otro es del otro Tenant.
        Centro("Planta sin cartera", Meses - 12, norte, sur);
        Centro("Almacén del otro Tenant", Meses - 12, norte, sur);
        var alcances = new Dictionary<Guid, AlcanceDatosServiceFalso>
        {
            [TenantNorte] = Alcance(norte, plantaNorte),
            [TenantSur] = Alcance(sur, almacenSur),
        };

        var agregado = await Handler(alcances).Handle(new ObtenerMiTrabajoAgregadoQuery(), CancellationToken.None);

        agregado.NoConsultados.Should().BeEmpty();
        Comprobar(TenantNorte, documentoNorte, Hoy.AddDays(3), plantaNorte);
        Comprobar(TenantSur, documentoSur, Hoy.AddDays(5), almacenSur);

        void Comprobar(Guid tenantId, Documento documento, DateOnly fecha, Centro centro)
        {
            var item = Items(agregado, tenantId).Should().ContainSingle().Which;
            item.DocumentoId.Should().Be(documento.Id);
            item.Fecha.Should().Be(fecha);
            item.Adelanto!.FechaDelDocumento.Should().Be(Hoy.AddYears(1));
            item.Adelanto.Centros.Should().Equal(new CentroConPlazo(centro.Id, centro.Nombre, fecha, centro.ClienteId));
        }
    }

    [Fact]
    public async Task Un_Tenant_sin_Centros_visibles_no_recibe_el_adelanto_y_el_otro_si()
    {
        var (norte, _) = Trabajador("Montajes Norte", "60005301A", Hoy.AddDays(3));
        var (sur, documentoSur) = Trabajador("Montajes Sur", "60005302G", Hoy.AddDays(5));
        Centro("Planta Norte", Meses, norte);
        var almacenSur = Centro("Almacén Sur", Meses, sur);

        var agregado = await Handler(new Dictionary<Guid, AlcanceDatosServiceFalso>
        {
            [TenantNorte] = Alcance(norte),
            [TenantSur] = Alcance(sur, almacenSur),
        }).Handle(new ObtenerMiTrabajoAgregadoQuery(), CancellationToken.None);

        Items(agregado, TenantNorte).Should().BeEmpty("una lista de Centros vacía es ninguno, y por su fecha propia aún no avisa");
        Items(agregado, TenantSur).Should().ContainSingle().Which.DocumentoId.Should().Be(documentoSur.Id);
    }

    private static IReadOnlyList<ItemBandejaDto> Items(MiTrabajoAgregadoDto agregado, Guid tenantId)
    {
        var tenant = agregado.Tenants.Single(t => t.TenantId == tenantId);
        return [.. tenant.BloqueoActuacion.Grupos.SelectMany(g => g.Items), .. tenant.BloqueoActuacion.SinGrupo, .. tenant.Proximos];
    }

    private (Trabajador Trabajador, Documento Documento) Trabajador(string empresa, string dni, DateOnly venceEnElCentro)
    {
        var empleadora = new Empresa(empresa);
        _empresas.ListaEmpresas.Add(empleadora);
        var trabajador = Domain.Trabajadores.Trabajador.DeEmpresa(empleadora.Id, "Ana", empresa, dni);
        _trabajadores.ListaTrabajadores.Add(trabajador);
        var documento = Documento.DeTrabajador(
            trabajador.Id, _tipo.Id, venceEnElCentro.AddMonths(-Meses), VigenciaDocumento.VenceEl(Hoy.AddYears(1)));
        _documentos.ListaDocumentos.Add(documento);
        return (trabajador, documento);
    }

    private Centro Centro(string nombre, int meses, params Trabajador[] asignados)
    {
        var centro = new Centro(Guid.NewGuid(), Guid.NewGuid(), nombre);
        _centros.ListaCentros.Add(centro);
        _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(_tipo.Id, centro.Id, periodicidadEspecialMeses: meses));
        foreach (var trabajador in asignados)
            _asignaciones.ListaAsignaciones.Add(new Asignacion(trabajador.Id, centro.Id, Hoy.AddMonths(-6)));
        return centro;
    }

    private static AlcanceDatosServiceFalso Alcance(Trabajador trabajador, params Centro[] centros) => new(
        tieneAccesoTotal: false, trabajadorIdsVisibles: [trabajador.Id], empresaIdsVisibles: [trabajador.EmpresaId!.Value],
        centroIdsVisibles: [.. centros.Select(c => c.Id)]);

    private ObtenerMiTrabajoAgregadoQueryHandler Handler(IReadOnlyDictionary<Guid, AlcanceDatosServiceFalso> alcances) => new(
        new MediadorPorTenant(tenant => AlertasDe(alcances[tenant])), _configuracion, _empresas, new CalculoEstadoCentroSinUso(),
        new AlcanceDatosServiceFalso(), NullLogger<ObtenerMiTrabajoAgregadoQueryHandler>.Instance,
        new CaeManager.Application.Plataforma.CoordenadaSesionPrivilegiadaAusente(), new TenantActualDeMiTrabajo());

    private Task<IReadOnlyList<AlertaDto>> AlertasDe(AlcanceDatosServiceFalso alcance)
    {
        var proyectos = new ProyectosQueryContextFalso();
        return new ObtenerAlertasQueryHandler(_configuracion, _documentos, _tipos, _trabajadores, _asignaciones, _centros, _empresas,
            new ResolverClientePrincipalService(_asignaciones, _centros, _empresas), alcance,
            new DocumentosFaltantesService(_tipos, _documentos, _centros), proyectos, proyectos)
            .Handle(new ObtenerAlertasQuery(), CancellationToken.None);
    }

    private sealed class MediadorPorTenant(Func<Guid, Task<IReadOnlyList<AlertaDto>>> alertas) : IMediator
    {
        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            object respuesta = request switch
            {
                ObtenerClientesAutorizadosQuery => new List<ClienteAutorizadoDto>
                {
                    new(TenantNorte, "Tenant Norte", EsOrigen: false),
                    new(TenantSur, "Tenant Sur", EsOrigen: false),
                },
                ObtenerAlertasQuery => await alertas(AmbitoTenantExplicito.TenantIdActual
                    ?? throw new InvalidOperationException("Las alertas de un Tenant se consultaron fuera de su ámbito.")),
                ObtenerRevisionesIaPendientesQuery => new List<RevisionIaDocumentoDto>(),
                ObtenerDocumentacionBloqueantePendienteQuery => new List<DocumentacionBloqueantePendienteDto>(),
                ObtenerVisitasUrgentesQuery => new List<VisitaListaDto>(),
                ObtenerSugerenciasVisitaCorreoPendientesQuery => new List<SugerenciaVisitaCorreoPendienteDto>(),
                ObtenerDeteccionesPendientesQuery => new List<DeteccionPendienteDto>(),
                ObtenerAcreditacionesPorProveedorQuery => new List<ProveedorAcreditacionesDto>(),
                _ => throw new NotSupportedException(request.GetType().Name),
            };
            return (TResponse)respuesta;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => throw new NotSupportedException();
    }

    private sealed class CalculoEstadoCentroSinUso : ICalculoEstadoCentroService
    {
        public Task<IReadOnlyDictionary<Guid, ResultadoEstadoCentro>> CalcularAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<Guid, FraccionCumplimiento>> CalcularCumplimientoAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ParDocumentalExigido>> ObtenerParesExigidosAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ParDocumentalDeEmpresaExigido>> ObtenerParesDeEmpresaExigidosAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
