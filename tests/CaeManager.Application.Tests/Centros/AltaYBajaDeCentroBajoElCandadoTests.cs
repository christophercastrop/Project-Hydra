using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Commands.CrearCentro;
using CaeManager.Application.Centros.Commands.EliminarCentro;
using CaeManager.Application.Centros.Commands.EliminarCentros;
using CaeManager.Application.Common;
using CaeManager.Application.Importacion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacionCombinada;
using CaeManager.Application.Tests.Asignaciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Empresas;
using CaeManager.Application.Tests.Importacion;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

/// <summary>
/// El alta de un Centro comparte candado con la baja de sus Empresas, y su baja, con las altas de Asignación. Cada prueba
/// confirma otra operación al tomar el candado y exige que la que esperaba decida con lo confirmado. Los candados reales se
/// prueban en <c>AltaYBajaDeCentroALaVezTests</c> (integración).
/// </summary>
public class AltaYBajaDeCentroBajoElCandadoTests
{
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly CentroRepositorioFalso _centros = new();
    private readonly AsignacionRepositorioFalso _asignaciones = new();
    private readonly SerializacionAltasAcreditacionEmpresaFalsa _altas = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly Empresa _cliente = Empresa.CrearComoCliente("Conservas Jalón S.A.", "B10380186", false, null, null);
    private readonly Empresa _contratista = new("Bodegas del Ebro S.L.", "B10380202");

    public AltaYBajaDeCentroBajoElCandadoTests() => _empresas.ListaEmpresas.AddRange([_cliente, _contratista]);

    // ---- Alta

    [Theory]
    [InlineData(true, "Centro.ClienteNoEncontrado")]
    [InlineData(false, "Centro.EmpresaNoEncontrada")]
    public async Task El_alta_relee_sus_Empresas_al_tomar_el_candado(bool laDelCliente, string codigo)
    {
        var candado = new LimitesDePrueba.CandadoEnMemoria
        {
            AlTomarlo = () => _empresas.ListaEmpresas.Remove(laDelCliente ? _cliente : _contratista),
        };

        var resultado = await CrearAsync(new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte(), candado);

        candado.Ejecuciones.Should().Be(1);
        resultado.Error.Codigo.Should().Be(codigo);
        _centros.Centros.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_alta_relee_la_cartera_al_tomar_el_candado()
    {
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        await alcance.ObtenerClienteIdsVisiblesAsync();

        var resultado = await CrearAsync(alcance, alcance, new() { AlTomarlo = alcance.Revocar });

        resultado.Error.Codigo.Should().Be("Centro.ClienteNoEncontrado");
        _centros.Centros.Should().BeEmpty();
    }

    [Fact]
    public async Task El_alta_con_sus_Empresas_activas_guarda_y_devuelve_el_Centro()
    {
        var resultado = await CrearAsync(new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte(), new());

        resultado.EsExitoso.Should().BeTrue();
        _centros.Centros.Should().ContainSingle().Which.Id.Should().Be(resultado.Valor);
        _unidad.VecesGuardado.Should().Be(1);
        _centros.Centros.Single().ViaAlta.Should().Be(ViaAltaCentro.Outbound);
    }

    [Fact]
    public async Task El_alta_compara_el_nombre_como_lo_guarda_sin_espacios_alrededor()
    {
        _centros.Centros.Add(new Centro(_cliente.Id, _contratista.Id, "Planta de Calatayud"));

        var resultado = await CrearAsync(
            new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte(), new(), " Planta de Calatayud ");

        resultado.Error.Codigo.Should().Be("Centro.NombreDuplicado");
        _centros.Centros.Should().ContainSingle();
    }

    [Fact]
    public async Task El_alta_deshecha_por_un_fallo_pasajero_se_repite_entera_y_devuelve_el_Centro_guardado()
    {
        var resultado = await CrearAsync(new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte(), new() { AntesDeRepetir = _centros.Centros.Clear });

        _unidad.VecesGuardado.Should().Be(2, "control: hubo dos intentos");
        _centros.Centros.Should().ContainSingle().Which.Id.Should().Be(resultado.Valor);
    }

    private Task<Result<Guid>> CrearAsync(
        IAlcanceDatosService alcance, IInvalidadorAlcance invalidador, LimitesDePrueba.CandadoEnMemoria candado,
        string nombre = "Planta de Calatayud") =>
        new CrearCentroCommandHandler(_centros, _empresas,
                new RequisitosMinimosDeCentro(new TiposDocumentoQueryContextFalso(), new TipoDocumentoCentroRepositorioFalso()), alcance, _unidad,
                LimitesDePrueba.Sobre(_empresas, new(), candado: candado), invalidador)
            .Handle(new CrearCentroCommand(_cliente.Id, _contratista.Id, nombre, null, null, null, null), default);

    // ---- Baja

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_baja_cierra_tambien_la_Asignacion_confirmada_mientras_esperaba_el_candado(bool lote)
    {
        var centro = AgregarCentro();
        _altas.AlTomarElCandado = () =>
            _asignaciones.Agregar(new Asignacion(Guid.NewGuid(), centro.Id, new DateOnly(2026, 1, 15)));

        var eliminados = await EliminarAsync(lote, centro.Id, new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte());

        eliminados.Should().Be(1);
        _altas.Llamadas.Should().Be(1);
        centro.EstaEliminado.Should().BeTrue();
        _asignaciones.Asignaciones.Should().ContainSingle().Which.EstaActiva.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_baja_relee_la_cartera_al_tomar_el_candado(bool lote)
    {
        var centro = AgregarCentro();
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        await alcance.ObtenerCentroIdsParaGestionAsync();
        _altas.AlTomarElCandado = alcance.Revocar;

        var eliminados = await EliminarAsync(lote, centro.Id, alcance, alcance);

        eliminados.Should().Be(0);
        centro.EstaEliminado.Should().BeFalse();
    }

    /// <summary>La baja se confirmó y, antes del reintento, otra persona restauró el Centro y le asignó a alguien: se respeta.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_baja_ya_confirmada_no_se_repite_sobre_lo_que_otra_persona_hizo_despues(bool lote)
    {
        var centro = AgregarCentro();
        _altas.AntesDeReintentarTrasConfirmar = () =>
        {
            centro.EstaEliminado.Should().BeTrue("control: la baja se confirmó");
            centro.Restaurar();
            _asignaciones.Agregar(new Asignacion(Guid.NewGuid(), centro.Id, new DateOnly(2026, 1, 15)));
        };

        var eliminados = await EliminarAsync(lote, centro.Id, new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte());

        eliminados.Should().Be(1);
        _unidad.VecesGuardado.Should().Be(1);
        centro.EstaEliminado.Should().BeFalse();
        _asignaciones.Asignaciones.Should().ContainSingle().Which.EstaActiva.Should().BeTrue();
    }

    /// <summary>El primer intento se deshizo: el reintento repite la baja entera, también el cierre de las Asignaciones.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_baja_que_se_reintenta_tras_deshacerse_se_repite_entera(bool lote)
    {
        var centro = AgregarCentro();
        _altas.AntesDeReintentarTrasDeshacer = () =>
        {
            centro.Restaurar();
            _asignaciones.Agregar(new Asignacion(Guid.NewGuid(), centro.Id, new DateOnly(2026, 1, 15)));
        };

        var eliminados = await EliminarAsync(lote, centro.Id, new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte());

        eliminados.Should().Be(1);
        centro.EstaEliminado.Should().BeTrue();
        _asignaciones.Asignaciones.Should().ContainSingle().Which.EstaActiva.Should().BeFalse();
    }

    /// <summary>El primer intento se deshizo y otra persona dio de baja el Centro: el reintento no se atribuye esa baja.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_baja_deshecha_no_se_atribuye_la_que_hizo_otra_persona(bool lote)
    {
        var centro = AgregarCentro();
        // Lo que ve el reintento: el Centro, de baja en la base por otra operación.
        _altas.AntesDeReintentarTrasDeshacer = () => centro.EstaEliminado.Should().BeTrue();

        (await EliminarAsync(lote, centro.Id, new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte())).Should().Be(0);
    }

    [Fact]
    public async Task El_lote_ya_confirmado_no_cuenta_como_eliminado_el_que_no_existia()
    {
        var centro = AgregarCentro();
        _altas.AntesDeReintentarTrasConfirmar = () => centro.EstaEliminado.Should().BeTrue("control: la baja se confirmó");

        var resultado = await new EliminarCentrosCommandHandler(_centros, _asignaciones, new AlcanceDatosServiceFalso(), _unidad,
                new CurrentUserServiceFalso(Guid.NewGuid()), _altas, new InvalidadorAlcanceInerte())
            .Handle(new EliminarCentrosCommand([centro.Id, Guid.NewGuid()]), default);

        resultado.Valor.IdsEliminados.Should().Equal(centro.Id);
        resultado.Valor.Errores.Should().ContainSingle();
    }

    [Fact]
    public async Task El_lote_en_el_que_no_cae_ninguno_no_guarda_nada_y_dice_por_que()
    {
        var resultado = await new EliminarCentrosCommandHandler(_centros, _asignaciones, new AlcanceDatosServiceFalso(), _unidad,
                new CurrentUserServiceFalso(Guid.NewGuid()), _altas, new InvalidadorAlcanceInerte())
            .Handle(new EliminarCentrosCommand([Guid.NewGuid()]), default);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Eliminados.Should().Be(0);
        resultado.Valor.Errores.Should().ContainSingle();
        _unidad.VecesGuardado.Should().Be(0);
    }

    private Centro AgregarCentro()
    {
        var centro = new Centro(_cliente.Id, _contratista.Id, "Planta de Calatayud");
        _centros.Agregar(centro);
        return centro;
    }

    private async Task<int> EliminarAsync(bool lote, Guid id, IAlcanceDatosService alcance, IInvalidadorAlcance invalidador)
    {
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid());
        if (lote)
            return (await new EliminarCentrosCommandHandler(_centros, _asignaciones, alcance, _unidad, usuario, _altas, invalidador)
                .Handle(new EliminarCentrosCommand([id]), default)).Valor.Eliminados;
        return (await new EliminarCentroCommandHandler(_centros, _asignaciones, alcance, _unidad, usuario, _altas, invalidador)
            .Handle(new EliminarCentroCommand(id), default)).EsExitoso ? 1 : 0;
    }

    // ---- Importaciones

    [Theory]
    [InlineData("ninguna")]
    [InlineData("cliente")]
    [InlineData("contratista")]
    public async Task La_importacion_combinada_con_Centros_nuevos_relee_sus_Empresas_al_tomar_el_candado(string baja)
    {
        var escenario = new EscenarioImportacionCombinada();
        escenario.EmpresaRepositorio.Empresas.AddRange([_cliente, _contratista]);
        var candado = new LimitesDePrueba.CandadoEnMemoria
        {
            AlTomarlo = () => escenario.EmpresasEnLaBase!.ListaEmpresas.RemoveAll(e =>
                e == (baja == "cliente" ? _cliente : baja == "contratista" ? _contratista : null)),
        };
        escenario.Limite = LimitesDePrueba.Sobre(_empresas, new(), candado: candado);
        var plan = EscenarioImportacionCombinada.Plan(centros:
            [new CentroImportadoDto("Planta de Calatayud", _cliente.RazonSocial, _contratista.RazonSocial, null, null, null, null, YaExiste: false)]);

        var resultado = await escenario.Handler().Handle(new EjecutarImportacionCombinadaCommand(plan, false), default);

        candado.Ejecuciones.Should().Be(1);
        if (baja == "ninguna")
            resultado.Valor.CentrosCreados.Should().Be(1);
        else
            resultado.Error.Codigo.Should().Be(ErroresCargaMasiva.EmpresaDadaDeBajaAlConfirmar.Codigo);
        (await escenario.OperacionImportacionRepositorio.ExisteAsync(plan.OperacionId)).Should().Be(baja == "ninguna");
    }

    [Fact]
    public async Task La_importacion_combinada_no_busca_en_la_base_las_Empresas_que_ella_misma_crea()
    {
        var escenario = new EscenarioImportacionCombinada();
        escenario.EmpresaRepositorio.Empresas.Add(_contratista);
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto("Conservas Nuevas S.A.", "B12345674", EsCritico: false, YaExiste: false, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")],
            centros: [new CentroImportadoDto("Planta de Calatayud", "Conservas Nuevas S.A.", _contratista.RazonSocial, null, null, null, null, YaExiste: false)]);

        var resultado = await escenario.Handler().Handle(new EjecutarImportacionCombinadaCommand(plan, false), default);

        resultado.Valor.CentrosCreados.Should().Be(1);
    }

    [Fact]
    public async Task La_importacion_omite_la_Asignacion_a_un_Centro_dado_de_baja_mientras_esperaba_el_candado()
    {
        var escenario = new EscenarioImportacion().ConTrabajadorExistente().ConCentroExistente();
        escenario.Serializacion.AlTomarElCandado = escenario.CentrosContexto.ListaCentros.Clear;
        var plan = EscenarioImportacion.Plan(asignaciones:
            [new AsignacionImportadaDto(EscenarioImportacion.DniConocido, EscenarioImportacion.CentroConocido, YaExiste: false)]);

        var resultado = await escenario.Handler().Handle(new EjecutarImportacionCommand(plan), default);

        resultado.Valor.AsignacionesCreadas.Should().Be(0);
        resultado.Valor.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("no existe");
        escenario.AsignacionRepositorio.Asignaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task La_importacion_omite_la_Asignacion_si_al_tomar_el_candado_hay_dos_Centros_con_ese_nombre()
    {
        var escenario = new EscenarioImportacion().ConTrabajadorExistente().ConCentroExistente();
        escenario.Serializacion.AlTomarElCandado = () => escenario.CentrosContexto.ListaCentros.Add(
            new Centro(_cliente.Id, _contratista.Id, EscenarioImportacion.CentroConocido));
        var plan = EscenarioImportacion.Plan(asignaciones:
            [new AsignacionImportadaDto(EscenarioImportacion.DniConocido, EscenarioImportacion.CentroConocido, YaExiste: false)]);

        var resultado = await escenario.Handler().Handle(new EjecutarImportacionCommand(plan), default);

        resultado.Valor.AsignacionesCreadas.Should().Be(0);
        resultado.Valor.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("Hay varios centros");
        escenario.AsignacionRepositorio.Asignaciones.Should().BeEmpty();
    }

    [Theory]
    [InlineData("PLANTA de Calatayud", true)]
    [InlineData("Planta de Ateca", false)]
    public async Task La_importacion_combinada_no_escribe_si_al_tomar_el_candado_ya_existe_un_Centro_que_iba_a_crear(
        string nombreDelOtro, bool choca)
    {
        var escenario = new EscenarioImportacionCombinada();
        escenario.EmpresaRepositorio.Empresas.AddRange([_cliente, _contratista]);
        escenario.Limite = LimitesDePrueba.Sobre(_empresas, new(), candado: new LimitesDePrueba.CandadoEnMemoria
        {
            AlTomarlo = () => escenario.CentrosContexto.ListaCentros.AddRange(
            [
                new Centro(_cliente.Id, _contratista.Id, nombreDelOtro),
                // El mismo nombre bajo otro Cliente empresarial no choca.
                new Centro(_contratista.Id, _contratista.Id, "Planta de Calatayud"),
            ]),
        });
        var plan = EscenarioImportacionCombinada.Plan(centros:
            [new CentroImportadoDto("Planta de Calatayud", _cliente.RazonSocial, _contratista.RazonSocial, null, null, null, null, YaExiste: false)]);

        var resultado = await escenario.Handler().Handle(new EjecutarImportacionCombinadaCommand(plan, false), default);

        if (choca)
            resultado.Error.Codigo.Should().Be(ErroresCargaMasiva.CentroCreadoAlConfirmar.Codigo);
        else
            resultado.Valor.CentrosCreados.Should().Be(1);
        (await escenario.OperacionImportacionRepositorio.ExisteAsync(plan.OperacionId)).Should().Be(!choca);
    }
}
