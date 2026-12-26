using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionEmpresasDeCentro;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionRequeridaDeCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentos;
using CaeManager.Application.Documentos.SituacionEnCentro;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

public class DocumentacionEmpresasCentroFase2Tests
{
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly AsignacionesFalso _asignaciones = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly ConfiguracionQueryContextFalso _configuracion = new();
    private readonly RequisitosFalso _mediador = new();
    private readonly Empresa _empresa = new("Empleadora Uno");
    private readonly Centro _centro;
    private readonly Guid _tipo = Guid.NewGuid();

    public DocumentacionEmpresasCentroFase2Tests()
    {
        _centro = new(Guid.NewGuid(), _empresa.Id, "Centro Uno");
        _centros.ListaCentros.Add(_centro);
        _empresas.ListaEmpresas.Add(_empresa);
        var trabajador = Trabajador.DeEmpresa(_empresa.Id, "Ana", "Alba", "60005301A");
        _trabajadores.ListaTrabajadores.Add(trabajador);
        _asignaciones.Lista.Add(new(trabajador.Id, _centro.Id, DiaDeNegocio.Hoy().AddDays(-5)));
        _configuracion.ListaParametrosSistema.Add(new(30, 7));
        _mediador.Filas = [new(_tipo, "Seguro", AmbitoAplicacion.Empresa, true, true, true, null, false, null, null)];
    }
    private Task<IReadOnlyList<DocumentacionEmpresaCentroDto>> Leer(IAlcanceDatosService? alcance = null) =>
        new ObtenerDocumentacionEmpresasDeCentroQueryHandler(_centros, _asignaciones, _trabajadores, _empresas,
            _documentos, _configuracion, alcance ?? new AlcanceDatosServiceFalso(), _mediador, new SituacionDocumentosSinDatos()).Handle(new(_centro.Id), CancellationToken.None);

    [Fact]
    public async Task Fuera_del_alcance_del_Centro_no_revela_Empresa_ni_documentos_ni_consulta_requisitos()
    {
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [], empresaIdsVisibles: [_empresa.Id]);
        (await Leer(alcance)).Should().BeEmpty();
        _mediador.Peticiones.Should().BeEmpty();
    }
    [Fact]
    public async Task Fuera_del_alcance_de_la_Empresa_no_revela_su_nombre_ni_documentos()
    {
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_centro.Id], empresaIdsVisibles: []);
        (await Leer(alcance)).Should().BeEmpty();
    }
    [Fact]
    public async Task Sin_gestion_CAE_no_exige_documentacion_ni_carga_requisitos()
    {
        _centro.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);
        (await Leer()).Should().BeEmpty();
        _mediador.Peticiones.Should().BeEmpty();
    }
    [Fact]
    public async Task Solo_las_Asignaciones_activas_del_Centro_aportan_Empresa()
    {
        var otra = new Empresa("Empresa con Asignación de baja");
        _empresas.ListaEmpresas.Add(otra);
        var trabajador = Trabajador.DeEmpresa(otra.Id, "Ana", "Alba", "60005301A");
        _trabajadores.ListaTrabajadores.Add(trabajador);
        _asignaciones.Lista.Clear();
        var baja = new Asignacion(trabajador.Id, _centro.Id, DiaDeNegocio.Hoy().AddDays(-1));
        baja.DarDeBaja(DiaDeNegocio.Hoy());
        _asignaciones.Lista.Add(baja);
        _asignaciones.Lista.Add(new(trabajador.Id, Guid.NewGuid(), DiaDeNegocio.Hoy()));
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_centro.Id], empresaIdsVisibles: [otra.Id]);
        (await Leer(alcance)).Should().BeEmpty();
    }
    [Fact]
    public async Task Ausente_y_exclusion_de_tipo_conservan_los_estados_sin_fraccion_de_Empresa()
    {
        var empresa = (await Leer()).Should().ContainSingle().Which;
        empresa.Documentos.Should().ContainSingle().Which.Estado.Should().Be(EstadoDocumento.Faltante);
        _mediador.Filas = _mediador.Filas.Select(r => r with { Aplica = false }).ToList();
        empresa = (await Leer()).Should().ContainSingle().Which;
        empresa.Documentos.Should().BeEmpty();
        typeof(DocumentacionEmpresaCentroDto).GetProperty("Cumplimiento").Should().BeNull();
    }
    [Fact]
    public async Task Un_tipo_de_Trabajador_no_se_exige_a_la_Empresa()
    {
        _mediador.Filas = _mediador.Filas.Select(r => r with { AmbitoAplicacion = AmbitoAplicacion.Trabajador }).ToList();
        (await Leer()).Should().ContainSingle().Which.Documentos.Should().BeEmpty();
    }
    [Fact]
    public async Task Un_documento_sustituido_no_cuenta_y_el_efectivo_prevalece_sobre_la_version_vencida()
    {
        var hoy = DiaDeNegocio.Hoy();
        var antiguo = Documento.DeEmpresa(_empresa.Id, _tipo, hoy.AddYears(-1), VigenciaDocumento.VenceEl(hoy.AddDays(-1)));
        var vigente = Documento.DeEmpresa(_empresa.Id, _tipo, hoy, VigenciaDocumento.VenceEl(hoy.AddDays(90)));
        _documentos.ListaDocumentos.AddRange([antiguo, vigente]);
        (await Leer()).Should().ContainSingle().Which.Documentos.Should().ContainSingle().Which.Estado.Should().Be(EstadoDocumento.Vigente);
        vigente.SustituirPor(Documento.DeEmpresa(_empresa.Id, _tipo, hoy, VigenciaDocumento.VenceEl(hoy.AddDays(180))), MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        (await Leer()).Should().ContainSingle().Which.Documentos.Should().ContainSingle().Which.Estado.Should().Be(EstadoDocumento.Vencido);
    }
    [Fact]
    public async Task La_tolerancia_se_presenta_sin_fraccion_de_Empresa()
    {
        var hoy = DiaDeNegocio.Hoy();
        _mediador.Filas = _mediador.Filas.Select(r => r with { ToleranciaDias = 10 }).ToList();
        _documentos.ListaDocumentos.Add(Documento.DeEmpresa(_empresa.Id, _tipo, hoy.AddMonths(-1), VigenciaDocumento.VenceEl(hoy.AddDays(-1))));
        var empresa = (await Leer()).Should().ContainSingle().Which;
        empresa.Documentos.Should().ContainSingle().Which.Estado.Should().Be(EstadoDocumento.EnTolerancia);
    }

    [Fact]
    public async Task Una_periodicidad_del_Centro_mas_larga_no_retrasa_la_fecha_desde_la_que_cuenta_la_tolerancia()
    {
        var hoy = DiaDeNegocio.Hoy();
        _mediador.Filas = _mediador.Filas.Select(r => r with { ToleranciaDias = 10, PeriodicidadEspecialMeses = 24 }).ToList();
        _documentos.ListaDocumentos.Add(Documento.DeEmpresa(_empresa.Id, _tipo, hoy.AddMonths(-1), VigenciaDocumento.VenceEl(hoy.AddDays(-1))));
        var documento = (await Leer()).Should().ContainSingle().Which.Documentos.Should().ContainSingle().Subject;
        documento.Estado.Should().Be(EstadoDocumento.EnTolerancia);
        documento.EnToleranciaHasta.Should().Be(hoy.AddDays(9));
    }

    [Theory]
    [InlineData(6, false, true, EstadoDocumento.Vencido)]
    [InlineData(9, false, true, EstadoDocumento.Proximo)]
    [InlineData(6, true, false, EstadoDocumento.Vigente)]
    [InlineData(null, false, false, EstadoDocumento.Vigente)]
    public async Task La_vigencia_y_la_fecha_son_las_que_valen_en_el_Centro(int? plazo, bool archivado, bool seAdelanta, EstadoDocumento estado)
    {
        var hoy = DiaDeNegocio.Hoy();
        // Con el plazo de nueve meses vence allí en unos veinte días.
        var emision = plazo == 9 ? hoy.AddDays(20).AddMonths(-9) : hoy.AddMonths(-8);
        _mediador.Filas = _mediador.Filas.Select(r => r with { PeriodicidadEspecialMeses = plazo, Archivado = archivado }).ToList();
        _documentos.ListaDocumentos.Add(Documento.DeEmpresa(_empresa.Id, _tipo, emision, VigenciaDocumento.VenceEl(hoy.AddMonths(4))));

        var documento = (await Leer()).Should().ContainSingle().Which.Documentos.Should().ContainSingle().Subject;

        documento.Estado.Should().Be(estado);
        documento.FechaVencimiento.Should().Be(seAdelanta ? emision.AddMonths(plazo!.Value) : hoy.AddMonths(4));
    }

    [Fact]
    public async Task La_relacion_de_subcontratacion_conserva_su_ruta_y_su_alcance()
    {
        var trabajador = Trabajador.DeSubcontrata(_empresa.Id, "Ana", "Alba", "60005301A");
        _trabajadores.ListaTrabajadores.Clear();
        _trabajadores.ListaTrabajadores.Add(trabajador);
        _asignaciones.Lista.Clear();
        _asignaciones.Lista.Add(new(trabajador.Id, _centro.Id, DiaDeNegocio.Hoy()));
        var negado = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_centro.Id], subcontrataIdsVisibles: []);
        (await Leer(negado)).Should().BeEmpty();
        var permitido = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_centro.Id], subcontrataIdsVisibles: [_empresa.Id]);
        (await Leer(permitido)).Should().ContainSingle().Which.DesdeRelacionSubcontrata.Should().BeTrue();
    }

    [Fact]
    public async Task La_lista_documental_se_ordena_del_peor_estado_al_mejor()
    {
        var hoy = DiaDeNegocio.Hoy();
        var segundo = Guid.NewGuid();
        _mediador.Filas = [.. _mediador.Filas, new(segundo, "Pendiente", AmbitoAplicacion.Empresa, true, true, true, null, false, null, null)];
        _documentos.ListaDocumentos.Add(Documento.DeEmpresa(_empresa.Id, _tipo, hoy, VigenciaDocumento.VenceEl(hoy.AddDays(90))));
        (await Leer()).Should().ContainSingle().Which.Documentos.Select(d => d.Estado).Should().Equal(EstadoDocumento.Faltante, EstadoDocumento.Vigente);
    }

    [Fact]
    public async Task La_Empresa_configurada_conserva_sus_exigidos_sin_Asignaciones_activas()
    {
        _asignaciones.Lista.Clear();
        var empresa = (await Leer()).Should().ContainSingle().Which;
        empresa.EmpresaId.Should().Be(_empresa.Id);
        empresa.Documentos.Should().ContainSingle().Which.Estado.Should().Be(EstadoDocumento.Faltante);
    }

    [Fact]
    public async Task La_acreditacion_proyectada_pertenece_al_Centro_solicitado_y_no_al_estado_en_TALVEG()
    {
        var hoy = DiaDeNegocio.Hoy();
        var documento = Documento.DeEmpresa(_empresa.Id, _tipo, hoy, VigenciaDocumento.VenceEl(hoy.AddDays(90)));
        _documentos.ListaDocumentos.Add(documento);
        var acreditacion = new AcreditacionResumenDto(Guid.NewGuid(), "Nalanda", EstadoAcreditacion.Rechazada);
        var reclamacion = new UltimaReclamacionDocumentoDto(DateTime.UtcNow, true);
        var situacion = new SituacionFalsa(new(
            new Dictionary<(Guid, Guid), IReadOnlyList<AcreditacionResumenDto>>
            {
                [(_centro.Id, documento.Id)] = [acreditacion],
                [(Guid.NewGuid(), documento.Id)] = [new(Guid.NewGuid(), "Otro portal", EstadoAcreditacion.Aceptada)]
            }, new Dictionary<Guid, UltimaReclamacionDocumentoDto> { [documento.Id] = reclamacion },
            new Dictionary<(Guid, Guid), UltimaReclamacionDocumentoDto>()));

        var empresas = await new ObtenerDocumentacionEmpresasDeCentroQueryHandler(_centros, _asignaciones,
            _trabajadores, _empresas, _documentos, _configuracion, new AlcanceDatosServiceFalso(), _mediador, situacion)
            .Handle(new(_centro.Id), CancellationToken.None);

        var fila = empresas.Should().ContainSingle().Which.Documentos.Should().ContainSingle().Which;
        fila.Estado.Should().Be(EstadoDocumento.Vigente);
        fila.AcreditacionesEnElCentro.Should().Equal(acreditacion);
        fila.UltimaReclamacion.Should().Be(reclamacion);
        situacion.Centros.Should().Equal(_centro.Id);
        situacion.Documentos.Should().Equal(documento.Id);
    }

    private sealed class SituacionFalsa(SituacionDocumentosEnCentros resultado) : ISituacionDocumentosEnCentrosService
    {
        public IReadOnlyCollection<Guid> Centros { get; private set; } = [];
        public IReadOnlyCollection<Guid> Documentos { get; private set; } = [];
        public Task<SituacionDocumentosEnCentros> CargarAsync(IReadOnlyCollection<Guid> centroIds,
            IReadOnlyCollection<Guid> documentoIds, IReadOnlyCollection<Guid> trabajadorIdsConAusentes,
            IReadOnlyCollection<Guid> tipoDocumentoIdsDeAusentes, CancellationToken cancellationToken)
        {
            Centros = centroIds;
            Documentos = documentoIds;
            return Task.FromResult(resultado);
        }
    }

    private sealed class AsignacionesFalso : IAsignacionesQueryContext
    {
        public List<Asignacion> Lista { get; } = [];
        public IQueryable<Asignacion> Asignaciones => new TestAsyncQueryable<Asignacion>(Lista.AsQueryable());
    }
    private sealed class RequisitosFalso : IMediator
    {
        public IReadOnlyList<DocumentacionRequeridaCentroDto> Filas { get; set; } = [];
        public List<object> Peticiones { get; } = [];
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Peticiones.Add(request);
            return Task.FromResult((TResponse)(object)Filas);
        }
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }
}
