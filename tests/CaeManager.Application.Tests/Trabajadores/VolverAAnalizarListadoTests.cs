using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Documentos.Commands.VolverAAnalizarListado;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.DocumentosIa;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Trabajadores.Queries.ObtenerAnalisisFallidosPorEmpresa;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Trabajadores;

/// <summary>Volver a pedir el análisis de un listado de personal que falló, y qué listados lo ofrecen.</summary>
public class VolverAAnalizarListadoTests
{
    private static readonly Guid QuienLoPide = Guid.NewGuid();

    private readonly MundoAcreditaciones _mundo = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly CaminosDeAltaAcreditacionesTests.ColaAnalisisEnMemoria _cola = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly ReservaLecturasIaFalsa _lecturasIa = new();
    private readonly DocumentoRepositorioFalso _documentos = new();
    private readonly TipoDocumento _tipo;
    private Documento _listado;
    private bool _iaHabilitada = true;

    public VolverAAnalizarListadoTests()
    {
        _tipo = _mundo.Tipo(RequisitoDocumental.No, AmbitoAplicacion.Empresa, "Listado de personal");
        _tipo.EstablecerLecturaIaActiva(true);
        _tipo.EstablecerDeteccionTrabajadoresActiva(true);
        _listado = Documento.DeEmpresa(_mundo.EmpresaId, _tipo.Id, new DateOnly(2026, 9, 1), VigenciaDocumento.NoCaduca, "listado.pdf");
        _mundo.DocumentosContexto.ListaDocumentos.Add(_listado);
        _documentos.Documentos.Add(_listado);
    }

    [Fact]
    public async Task Un_analisis_agotado_vuelve_a_la_cola_a_nombre_de_quien_lo_pide()
    {
        var trabajo = Agotado();

        (await PedirAsync()).EsExitoso.Should().BeTrue();

        _cola.Trabajos.Should().ContainSingle("se reutiliza el trabajo").Which.Should().BeSameAs(trabajo);
        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente);
        trabajo.UsuarioSolicitanteId.Should().Be(QuienLoPide);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_uno_en_marcha_no_se_pide_otro(bool procesando)
    {
        Agotado();
        var enMarcha = Encolar();
        if (procesando) enMarcha.MarcarEnProceso();

        await DebeRechazarseAsync("AnalisisPersonal.EnMarcha");
    }

    [Fact]
    public async Task La_segunda_peticion_seguida_no_pide_otro()
    {
        Agotado();

        (await PedirAsync()).EsExitoso.Should().BeTrue();

        (await PedirAsync()).Error.Codigo.Should().Be("AnalisisPersonal.EnMarcha");
    }

    [Fact]
    public async Task Uno_completado_o_descartado_no_se_repite()
    {
        var trabajo = Encolar();
        trabajo.MarcarCompletado();
        await DebeRechazarseAsync("AnalisisPersonal.SinFallo");

        trabajo.MarcarDescartado("Motivo");
        await DebeRechazarseAsync("AnalisisPersonal.SinFallo");
    }

    [Theory]
    [InlineData("FileNotFoundException")]
    [InlineData("NotSupportedException")]
    public async Task Un_fallo_que_no_se_reintenta_tampoco_se_vuelve_a_pedir(string error)
    {
        Encolar().RegistrarFalloDefinitivo(error);

        await DebeRechazarseAsync("AnalisisPersonal.ArchivoIlegible");
        (await FallidosAsync()).Should().ContainSingle().Which.SePuedeRepetir.Should().BeFalse();
    }

    [Fact]
    public async Task Sin_el_Documento_a_la_vista_no_se_pide()
    {
        Agotado();

        await DebeRechazarseAsync("Documento.NoEncontrado", new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, empresaIdsVisibles: [_mundo.EmpresaId], empresaIdsParaGestion: []));
    }

    [Fact]
    public async Task Un_listado_ya_renovado_no_se_analiza_ni_se_ofrece()
    {
        Agotado();
        _listado.SustituirPor(_mundo.DocumentoDeEmpresa(_tipo), MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);

        await DebeRechazarseAsync("Documento.EnHistorial");
        (await FallidosAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Si_otra_persona_lo_renovo_despues_de_cargarlo_no_se_pide()
    {
        Agotado();
        _documentos.CambioEnLaBase = d => d.SustituirPor(_mundo.DocumentoDeEmpresa(_tipo), MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);

        await DebeRechazarseAsync("Documento.EnHistorial");
    }

    [Fact]
    public async Task Un_listado_eliminado_no_se_encuentra()
    {
        Agotado();
        _listado.MarcarComoEliminado(Guid.NewGuid());

        await DebeRechazarseAsync("Documento.NoEncontrado");
    }

    [Fact]
    public async Task Un_listado_sin_archivo_ni_se_pide_ni_se_ofrece()
    {
        _listado = Documento.DeEmpresa(_mundo.EmpresaId, _tipo.Id, new DateOnly(2026, 9, 1), VigenciaDocumento.NoCaduca);
        _mundo.DocumentosContexto.ListaDocumentos.Add(_listado);
        _documentos.Documentos.Add(_listado);
        Agotado();

        await DebeRechazarseAsync("AnalisisPersonal.ArchivoIlegible");
        (await FallidosAsync()).Should().ContainSingle().Which.SePuedeRepetir.Should().BeFalse();
    }

    [Fact]
    public async Task Sin_tratamiento_con_IA_habilitado_no_se_pide()
    {
        Agotado();
        _iaHabilitada = false;

        await DebeRechazarseAsync("AnalisisPersonal.NoPermitido");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Sin_la_lectura_o_la_deteccion_activas_no_se_pide_ni_se_ofrece(bool lectura, bool deteccion)
    {
        Agotado();
        _tipo.EstablecerLecturaIaActiva(lectura);
        _tipo.EstablecerDeteccionTrabajadoresActiva(deteccion);

        await DebeRechazarseAsync("AnalisisPersonal.NoPermitido");
        (await FallidosAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Si_todos_los_Clientes_empresariales_la_desactivaron_no_se_pide_y_con_uno_activo_si()
    {
        var trabajo = Agotado();
        var clientes = new[] { "B10380186", "B12345674" }.Select(cif => Empresa.CrearComoCliente("Cliente", cif, esCritico: false, notas: null, ejecutivoUsuarioId: null)).ToList();
        _empresas.ListaEmpresas.AddRange(clientes);
        _empresas.ListaRelacionesEmpresariales.AddRange(clientes.Select(c => RelacionEmpresarial.Crear(_mundo.EmpresaId, c.Id, DateTime.UtcNow)));
        var configuraciones = _mundo.TiposDocumentoContexto.ListaConfiguracionesIaDocumentoCliente;
        configuraciones.AddRange(clientes.Select(c => new ConfiguracionIaDocumentoCliente(c.Id, _tipo.Id, activa: false)));

        await DebeRechazarseAsync("AnalisisPersonal.NoPermitido");

        configuraciones.RemoveAt(0);
        (await PedirAsync()).EsExitoso.Should().BeTrue();
        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente);
    }

    [Fact]
    public async Task Con_propuestas_por_resolver_del_mismo_listado_no_se_pide()
    {
        Agotado();
        _mundo.TrabajadoresContexto.ListaDeteccionesTrabajador.Add(
            DeteccionTrabajador.Nuevo(_listado.Id, _mundo.EmpresaId, "Ana", "Gómez", "12345678Z"));

        await DebeRechazarseAsync("AnalisisPersonal.NoPermitido");
    }

    [Fact]
    public async Task Solo_se_ofrecen_los_listados_de_la_Empresa_cuyo_ultimo_analisis_fallo()
    {
        Agotado();
        var otroTipo = _mundo.Tipo(RequisitoDocumental.No, AmbitoAplicacion.Empresa, "RNT");
        otroTipo.EstablecerLecturaIaActiva(true);
        otroTipo.EstablecerDeteccionTrabajadoresActiva(true);
        var recuperado = _mundo.DocumentoDeEmpresa(otroTipo);
        Agotar(Encolar(recuperado));
        await Task.Delay(20);
        Encolar(recuperado).MarcarCompletado();

        var fallido = (await FallidosAsync()).Should().ContainSingle().Subject;
        fallido.DocumentoId.Should().Be(_listado.Id);
        fallido.TipoDocumento.Should().Be("Listado de personal");
        fallido.SePuedeRepetir.Should().BeTrue();
        (await FallidosAsync(Guid.NewGuid())).Should().BeEmpty("es de otra Empresa");
    }

    [Fact]
    public async Task Los_listados_fallidos_exigen_alcance_de_gestion_de_la_Empresa()
    {
        Agotado();

        var resultado = await ConsultarAsync(_mundo.EmpresaId, new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, empresaIdsVisibles: [_mundo.EmpresaId], empresaIdsParaGestion: []));

        resultado.Error.Codigo.Should().Be("Empresa.NoEncontrada");
    }

    private TrabajoAnalisisDocumento Encolar(Documento? documento = null)
    {
        var trabajo = new TrabajoAnalisisDocumento((documento ?? _listado).Id, Guid.NewGuid(), TipoAnalisisDocumento.DeteccionTrabajadores);
        _cola.Agregar(trabajo);
        return trabajo;
    }

    private TrabajoAnalisisDocumento Agotado() => Agotar(Encolar());

    [Theory]
    [InlineData(LimitesLecturasIa.CodigoDocumento)]
    [InlineData(LimitesLecturasIa.CodigoTenant)]
    public async Task Sin_lecturas_disponibles_no_se_vuelve_a_pedir_y_despues_si(string codigo)
    {
        Agotado();
        _lecturasIa.Limite = codigo == LimitesLecturasIa.CodigoTenant ? LimitesLecturasIa.DelTenant() : LimitesLecturasIa.DelDocumento();
        await DebeRechazarseAsync(codigo);

        _lecturasIa.Limite = null;
        (await PedirAsync()).EsExitoso.Should().BeTrue();
    }

    private static TrabajoAnalisisDocumento Agotar(TrabajoAnalisisDocumento trabajo)
    {
        for (var i = 0; i < TrabajoAnalisisDocumento.MaximoIntentos; i++)
            trabajo.RegistrarFallo("InvalidOperationException");
        return trabajo;
    }

    private async Task DebeRechazarseAsync(string codigo, AlcanceDatosServiceFalso? alcance = null)
    {
        var antes = _cola.Trabajos.Select(t => t.Estado).ToList();
        var guardados = _unidad.VecesGuardado;

        (await PedirAsync(alcance)).Error.Codigo.Should().Be(codigo);

        _cola.Trabajos.Select(t => t.Estado).Should().Equal(antes);
        _unidad.VecesGuardado.Should().Be(guardados);
    }

    private Task<Result> PedirAsync(AlcanceDatosServiceFalso? alcance = null)
    {
        return new VolverAAnalizarListadoCommandHandler(
                _documentos, _cola, alcance ?? new AlcanceDatosServiceFalso(), _empresas,
                _mundo.TiposDocumentoContexto, _mundo.TrabajadoresContexto, new InstruccionFalsa(_iaHabilitada), _lecturasIa,
                new TenantActualFijoFalso(), new CurrentUserServiceFalso(QuienLoPide), _unidad)
            .Handle(new VolverAAnalizarListadoCommand(_listado.Id), CancellationToken.None);
    }

    private async Task<IReadOnlyList<AnalisisFallidoDto>> FallidosAsync(Guid? empresaId = null) =>
        (await ConsultarAsync(empresaId ?? _mundo.EmpresaId, new AlcanceDatosServiceFalso())).Valor;

    private Task<Result<IReadOnlyList<AnalisisFallidoDto>>> ConsultarAsync(Guid empresaId, AlcanceDatosServiceFalso alcance) =>
        new ObtenerAnalisisFallidosPorEmpresaQueryHandler(_mundo.DocumentosContexto, _mundo.TiposDocumentoContexto, _cola, alcance)
            .Handle(new ObtenerAnalisisFallidosPorEmpresaQuery(empresaId), CancellationToken.None);

    private sealed class InstruccionFalsa(bool habilitada) : IInstruccionTratamientoIaService
    {
        public Task<bool> EstaHabilitadaAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(habilitada);
    }
}
