using CaeManager.Application.Importacion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacionCombinada;
using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Empresas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Application.Tests.Importacion;

/// <summary>
/// Con «Reemplazar», lo que se aceptó es lo que anunció el análisis: si al confirmar un registro dado por nuevo ya existe, uno
/// dado por existente ya no está o se cerraría una Relación Empresarial que entonces no estaba, no se escribe nada.
/// </summary>
public class EjecutarImportacionCombinadaRegistrosPosterioresTests
{
    private const string Proveedora = "Empresa Propia S.L.";
    private const string NombreCliente = "Cliente Uno S.A.";
    private const string CifCliente = "A58818501";
    private const string Dni = "12345678Z";

    private readonly EscenarioImportacionCombinada _escenario = new();
    private readonly Empresa _propia = new(Proveedora);
    private readonly Empresa _cliente =
        Empresa.CrearComoCliente(NombreCliente, CifCliente, esCritico: false, notas: null, ejecutivoUsuarioId: null);
    private bool _guardado;

    public EjecutarImportacionCombinadaRegistrosPosterioresTests()
    {
        _escenario.Relaciones.Permitir = true;
        _escenario.OperacionImportacionRepositorio.AlGuardar = () => _guardado = true;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fusionar_revalida_la_Relacion_Empresarial_pedida_antes_de_guardar_el_Centro(bool seCierra)
    {
        ExistenLasEmpresas();
        var relacion = RelacionEmpresarial.Crear(_propia.Id, _cliente.Id, DateTime.UtcNow.AddDays(-1));
        _escenario.RelacionesExistentes.Add(relacion);
        var candado = new LimitesDePrueba.CandadoEnMemoria
        {
            AlTomarlo = () =>
            {
                _escenario.CentroRepositorio.Centros.Should().BeEmpty(
                    "el alta debe fecharse bajo el mismo candado que toma el cierre mensual");
                if (seCierra) relacion.Cerrar(DateTime.UtcNow);
            },
        };
        _escenario.Limite = LimitesDePrueba.Sobre(new EmpresasQueryContextFalso(), new AlertaOperativaFalsa(), candado: candado);
        var plan = EscenarioImportacionCombinada.Plan(
            empresas: [new EmpresaCombinadaImportadaDto(Proveedora, [NombreCliente], YaExiste: true, Fila: 2, ClientesConRelacion: [_cliente.Id])],
            centros: [new CentroImportadoDto("Centro A", NombreCliente, Proveedora, null, null, null, null, YaExiste: false)]);

        var resultado = await ConfirmarAsync(plan, reemplazar: false);

        candado.Ejecuciones.Should().Be(1);
        _escenario.Relaciones.Agregadas.Should().BeEmpty();
        if (seCierra)
        {
            resultado.EsFallido.Should().BeTrue();
            resultado.Error.Codigo.Should().Be("Importacion.RelacionCerradaAlConfirmar");
            _guardado.Should().BeFalse();
            _escenario.OperacionImportacionRepositorio.VecesDescartado.Should().BePositive();
            (await _escenario.OperacionImportacionRepositorio.ExisteAsync(plan.OperacionId)).Should().BeFalse();
            return;
        }

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.CentrosCreados.Should().Be(1);
        _guardado.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Solo_se_cierran_las_Relaciones_que_habia_al_analizar(bool estabaAlAnalizar)
    {
        ExistenLasEmpresas();
        _escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(_propia.Id, _cliente.Id, DateTime.UtcNow));

        var resultado = await ConfirmarAsync(EscenarioImportacionCombinada.Plan(empresas:
        [
            new EmpresaCombinadaImportadaDto(Proveedora, [], YaExiste: true, Fila: 2, ClientesConRelacion: estabaAlAnalizar ? [_cliente.Id] : []),
        ]));

        if (!estabaAlAnalizar)
        {
            NoSeHaEscritoNada(resultado);
            return;
        }

        resultado.EsExitoso.Should().BeTrue();
        _escenario.Relaciones.Cerradas.Should().Equal((_propia.Id, _cliente.Id));
    }

    /// <summary>
    /// La regla de la edición de la Empresa (PD-1): la Relación con operación viva se queda, se avisa y lo demás se aplica. También
    /// si el Centro llega en el mismo archivo, aunque su fila se omita.
    /// </summary>
    [Theory]
    [InlineData("en el sistema")]
    [InlineData("en el archivo")]
    [InlineData("en el archivo, omitido")]
    [InlineData("asignación")]
    public async Task La_Relacion_con_operacion_viva_no_se_cierra_y_las_demas_si(string operacion)
    {
        var otro = Empresa.CrearComoCliente("Cliente Dos S.A.", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        ExistenLasEmpresas();
        _escenario.EmpresaRepositorio.Empresas.Add(otro);
        foreach (var cliente in new[] { _cliente, otro })
            _escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(_propia.Id, cliente.Id, DateTime.UtcNow));
        IReadOnlyList<CentroImportadoDto> centros = [];
        switch (operacion)
        {
            case "en el sistema":
                _escenario.CentrosContexto.ListaCentros.Add(new Centro(_cliente.Id, _propia.Id, "Centro A", null, null, null, null));
                break;
            case "asignación":
                var centro = new Centro(otro.Id, _cliente.Id, "Centro B", null, null, null, null);
                var trabajador = Trabajador.DeSubcontrata(_propia.Id, "Ana", "Prueba", Dni);
                _escenario.CentrosContexto.ListaCentros.Add(centro);
                _escenario.TrabajadoresContexto.ListaTrabajadores.Add(trabajador);
                _escenario.AsignacionesContexto.ListaAsignaciones.Add(new CaeManager.Domain.Asignaciones.Asignacion(trabajador.Id, centro.Id, new DateOnly(2026, 1, 1)));
                break;
            default:
                // La fila se omite cuando el Centro de ese nombre ya es de otra Empresa.
                var deOtraEmpresa = operacion == "en el archivo, omitido";
                if (deOtraEmpresa)
                    _escenario.CentrosContexto.ListaCentros.Add(new Centro(_cliente.Id, otro.Id, "Centro A", null, null, null, null));
                centros = [new CentroImportadoDto("Centro A", NombreCliente.ToUpperInvariant(), Proveedora, null, null, null, null, YaExiste: deOtraEmpresa, Fila: 3)];
                break;
        }

        var resultado = await ConfirmarAsync(EscenarioImportacionCombinada.Plan(
            empresas: [new EmpresaCombinadaImportadaDto(Proveedora, [], YaExiste: true, Fila: 2, ClientesConRelacion: [_cliente.Id, otro.Id])],
            centros: centros));

        resultado.EsExitoso.Should().BeTrue();
        _guardado.Should().BeTrue();
        _escenario.Relaciones.Cerradas.Should().Equal((_propia.Id, otro.Id));
        resultado.Valor.EmpresasActualizadas.Should().Be(1);
        resultado.Valor.CentrosCreados.Should().Be(operacion == "en el archivo" ? 1 : 0);
        resultado.Valor.Omitidos.Should().HaveCount(operacion == "en el archivo, omitido" ? 1 : 0);
        var aviso = resultado.Valor.Advertencias.Should().ContainSingle().Subject;
        (aviso.Hoja, aviso.Fila, aviso.Motivo).Should().Be(("Empresas", 2, MotivosDeOmision.RelacionConOperacionViva([NombreCliente])));
    }

    [Fact]
    public async Task Si_no_se_cierra_ninguna_la_Empresa_no_cuenta_como_actualizada()
    {
        ExistenLasEmpresas();
        ExistenElCentroYElTrabajador();
        _escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(_propia.Id, _cliente.Id, DateTime.UtcNow));

        var resultado = await ConfirmarAsync(EscenarioImportacionCombinada.Plan(
            empresas: [new EmpresaCombinadaImportadaDto(Proveedora, [], YaExiste: true, Fila: 2, ClientesConRelacion: [_cliente.Id])]));

        _escenario.Relaciones.Cerradas.Should().BeEmpty();
        resultado.Valor.EmpresasActualizadas.Should().Be(0);
        resultado.Valor.Advertencias.Should().ContainSingle();
    }

    public static TheoryData<string> Hojas => ["Clientes", "Empresas", "Centros", "Trabajadores"];

    [Theory]
    [MemberData(nameof(Hojas))]
    public async Task Un_registro_dado_por_nuevo_que_ya_existe_para_la_carga(string hoja)
    {
        ExistenLasEmpresas();
        ExistenElCentroYElTrabajador();

        NoSeHaEscritoNada(await ConfirmarAsync(PlanDe(hoja, yaExiste: false)));
    }

    [Theory]
    [MemberData(nameof(Hojas))]
    public async Task Un_registro_dado_por_existente_que_ya_no_esta_para_la_carga(string hoja)
    {
        if (hoja is "Centros" or "Trabajadores") ExistenLasEmpresas();

        NoSeHaEscritoNada(await ConfirmarAsync(PlanDe(hoja, yaExiste: true)));
    }

    [Theory]
    [MemberData(nameof(Hojas))]
    public async Task Sin_cambios_desde_el_analisis_se_reemplaza(string hoja)
    {
        ExistenLasEmpresas();
        ExistenElCentroYElTrabajador();

        var plan = PlanDe(hoja, yaExiste: true) with
        {
            CentrosAlAnalizar = new Dictionary<int, Guid> { [2] = _escenario.CentrosContexto.ListaCentros.Single().Id },
            TrabajadoresAlAnalizar = new Dictionary<int, Guid> { [2] = _escenario.TrabajadoresContexto.ListaTrabajadores.Single().Id },
        };
        (await ConfirmarAsync(plan)).EsExitoso.Should().BeTrue();
        _guardado.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Hojas))]
    public async Task Reemplazar_sin_la_identidad_de_la_fila_existente_exige_otro_analisis(string hoja)
    {
        ExistenLasEmpresas();
        ExistenElCentroYElTrabajador();

        NoSeHaEscritoNada(await ConfirmarAsync(PlanDe(hoja, yaExiste: true) with
        {
            ClientesAlAnalizar = new Dictionary<int, Guid>(),
            EmpresasAlAnalizar = new Dictionary<int, Guid>(),
        }));
    }

    /// <summary>Entre el análisis y la confirmación, el nombre citado pasa a otro Cliente.</summary>
    [Theory]
    [InlineData("Empresas")]
    [InlineData("Centros")]
    public async Task Un_Cliente_citado_que_ya_no_es_el_del_analisis_para_la_carga(string hoja)
    {
        ExistenLasEmpresas();
        var plan = hoja == "Empresas"
            ? EscenarioImportacionCombinada.Plan(empresas: [new EmpresaCombinadaImportadaDto(Proveedora, [NombreCliente], YaExiste: true, Fila: 2)])
            : PlanDe(hoja, yaExiste: false);

        NoSeHaEscritoNada(await ConfirmarAsync(plan with { ClientesCitados = new Dictionary<string, Guid> { [NombreCliente] = Guid.NewGuid() } }));
    }

    /// <summary>Con dos filas de la misma Empresa, lo que una no cita puede pedirlo la otra: no se cierra nada, en ningún orden.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dos_filas_de_la_misma_Empresa_no_cierran_lo_que_cita_la_otra(bool primeroLaVacia)
    {
        ExistenLasEmpresas();
        _escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(_propia.Id, _cliente.Id, DateTime.UtcNow));
        EmpresaCombinadaImportadaDto Fila(int fila, bool vacia) =>
            new(Proveedora, vacia ? [] : [NombreCliente], YaExiste: true, fila, ClientesConRelacion: [_cliente.Id]);

        var resultado = await ConfirmarAsync(EscenarioImportacionCombinada.Plan(
            empresas: [Fila(2, primeroLaVacia), Fila(3, !primeroLaVacia)]));

        resultado.EsExitoso.Should().BeTrue();
        _escenario.Relaciones.Cerradas.Should().BeEmpty();
        resultado.Valor.Advertencias.Should().Contain(a => a.Motivo.Contains("más de una fila"));
    }

    [Fact]
    public async Task Un_Trabajador_dado_por_existente_que_esta_en_la_Papelera_para_la_carga()
    {
        ExistenLasEmpresas();
        _escenario.TrabajadorRepositorio.DnisEnPapelera.Add(Dni);

        NoSeHaEscritoNada(await ConfirmarAsync(PlanDe("Trabajadores", yaExiste: true)));
    }

    /// <summary>
    /// Con autoridad acotada, el análisis da por nuevo lo que existe fuera del ámbito. La escritura lo omite con el motivo
    /// uniforme y no para la carga: parar diría que existe.
    /// </summary>
    [Theory]
    [MemberData(nameof(Hojas))]
    public async Task Un_registro_de_fuera_del_ambito_no_para_la_carga(string hoja)
    {
        ExistenLasEmpresas();
        ExistenElCentroYElTrabajador();
        var ambito = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: hoja == "Clientes" ? [] : [_cliente.Id], empresaIdsVisibles: hoja == "Empresas" ? [] : [_propia.Id],
            centroIdsVisibles: [], trabajadorIdsVisibles: []);

        var resultado = await ConfirmarAsync(PlanDe(hoja, yaExiste: false), ambito: ambito);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("fuera de tu ámbito");
    }

    /// <summary>«Completar» no sobrescribe ni cierra nada: no necesita parar.</summary>
    [Theory]
    [MemberData(nameof(Hojas))]
    public async Task Sin_reemplazar_la_carga_sigue(string hoja)
    {
        ExistenLasEmpresas();
        ExistenElCentroYElTrabajador();

        (await ConfirmarAsync(PlanDe(hoja, yaExiste: false), reemplazar: false)).EsExitoso.Should().BeTrue();
    }

    /// <summary>Lo que crea o renombra la propia carga no es un cambio posterior al análisis, se cite con el nombre que se cite.</summary>
    [Theory]
    [InlineData("Cliente Uno Renovado S.A.", false)]
    [InlineData(NombreCliente, true)]
    public async Task Un_Cliente_que_renombra_la_misma_carga_no_la_para(string citado, bool citadoYaExiste)
    {
        ExistenLasEmpresas();
        ExistenElCentroYElTrabajador();

        var resultado = await ConfirmarAsync(EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto("Cliente Uno Renovado S.A.", CifCliente, EsCritico: false, YaExiste: true, Fila: 2)],
            empresas: [new EmpresaCombinadaImportadaDto(citado, [], citadoYaExiste, Fila: 2)],
            centros: [new CentroImportadoDto("Centro A", citado, Proveedora, "C-2", null, null, null, YaExiste: true, Fila: 2)]) with
        {
            CentrosAlAnalizar = new Dictionary<int, Guid> { [2] = _escenario.CentrosContexto.ListaCentros.Single().Id },
        });

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.CentrosActualizados.Should().Be(1);
    }

    [Fact]
    public async Task Un_Cliente_que_crea_la_misma_carga_no_la_para()
    {
        var resultado = await ConfirmarAsync(EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto(NombreCliente, CifCliente, EsCritico: false, YaExiste: false, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")],
            empresas: [new EmpresaCombinadaImportadaDto(NombreCliente, [], YaExiste: false, Fila: 2)]));

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.ClientesCreados.Should().Be(1);
    }

    /// <summary>
    /// La comparación se hace bajo el candado: ve lo que otra sesión confirmó mientras se esperaba. Y si fue otra confirmación
    /// de esta misma operación, la respuesta es que ya está hecha, no que los datos han cambiado.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lo_confirmado_mientras_se_espera_el_candado_se_ve(bool mismaOperacion)
    {
        _escenario.EmpresaRepositorio.Empresas.Add(_propia);
        var plan = PlanDe("Trabajadores", yaExiste: false);
        var candado = new LimitesDePrueba.CandadoEnMemoria
        {
            AlTomarlo = () =>
            {
                _escenario.TrabajadoresContexto.ListaTrabajadores.Add(Trabajador.DeEmpresa(_propia.Id, "Ana", "Prueba", Dni));
                if (mismaOperacion) _escenario.OperacionImportacionRepositorio.ConfirmarDesdeOtraEjecucion(plan.OperacionId);
            },
        };
        _escenario.Limite = LimitesDePrueba.Sobre(new EmpresasQueryContextFalso(), new AlertaOperativaFalsa(), candado: candado);

        var resultado = await ConfirmarAsync(plan);

        if (!mismaOperacion)
        {
            NoSeHaEscritoNada(resultado);
            return;
        }

        resultado.Valor.Should().BeEquivalentTo(ResultadoImportacionCombinadaDto.YaEjecutada());
        _guardado.Should().BeFalse();
    }

    /// <summary>Otra sesión cambia una de las filas durante el guardado: quien importa recibe el aviso y nada queda pendiente en el circuito.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_choque_al_guardar_se_avisa_y_no_deja_nada_pendiente(bool reemplazar)
    {
        ExistenLasEmpresas();
        _escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(_propia.Id, _cliente.Id, DateTime.UtcNow));
        var descartadoAntes = 0;
        _escenario.OperacionImportacionRepositorio.AlGuardar = () =>
        {
            descartadoAntes = _escenario.OperacionImportacionRepositorio.VecesDescartado;
            throw new DbUpdateConcurrencyException("La fila cambió.");
        };
        var plan = EscenarioImportacionCombinada.Plan(empresas:
            [new EmpresaCombinadaImportadaDto(Proveedora, [], YaExiste: true, Fila: 2, ClientesConRelacion: [_cliente.Id])]);

        var resultado = await new ConcurrenciaBehavior<EjecutarImportacionCombinadaCommand, Result<ResultadoImportacionCombinadaDto>>()
            .Handle(new EjecutarImportacionCombinadaCommand(plan, reemplazar), _ => ConfirmarAsync(plan, reemplazar), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Concurrencia.Conflicto");
        _escenario.OperacionImportacionRepositorio.VecesDescartado.Should().Be(descartadoAntes + 1);
        (await _escenario.OperacionImportacionRepositorio.ExisteAsync(plan.OperacionId)).Should().BeFalse();
    }

    private void ExistenLasEmpresas() => _escenario.EmpresaRepositorio.Empresas.AddRange([_propia, _cliente]);

    private void ExistenElCentroYElTrabajador()
    {
        _escenario.CentrosContexto.ListaCentros.Add(new Centro(_cliente.Id, _propia.Id, "Centro A", "C-1", null, null, null));
        _escenario.TrabajadoresContexto.ListaTrabajadores.Add(Trabajador.DeEmpresa(_propia.Id, "Ana", "Prueba", Dni));
    }

    private static PlanImportacionCombinadaDto PlanDe(string hoja, bool yaExiste) => hoja switch
    {
        "Clientes" => EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto(NombreCliente, CifCliente, EsCritico: true, yaExiste, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")]),
        "Empresas" => EscenarioImportacionCombinada.Plan(empresas: [new EmpresaCombinadaImportadaDto(Proveedora, [], yaExiste, Fila: 2)]),
        "Centros" => EscenarioImportacionCombinada.Plan(
            centros: [new CentroImportadoDto("Centro A", NombreCliente, Proveedora, "C-2", null, null, null, yaExiste, Fila: 2)]),
        _ => EscenarioImportacionCombinada.Plan(
            trabajadores: [new TrabajadorImportadoDto(Proveedora, "Ana", "Prueba", Dni, null, "nuevo@ejemplo.invalid", yaExiste, Fila: 2)]),
    };

    private Task<Result<ResultadoImportacionCombinadaDto>> ConfirmarAsync(
        PlanImportacionCombinadaDto plan, bool reemplazar = true, AlcanceDatosServiceFalso? ambito = null) =>
        _escenario.Handler(ambito, ambito is null ? AutoridadCargaMasiva.Total : AutoridadCargaMasiva.Acotada).Handle(new EjecutarImportacionCombinadaCommand(_escenario.ConIdentidades(plan), reemplazar), CancellationToken.None);

    private void NoSeHaEscritoNada(Result<ResultadoImportacionCombinadaDto> resultado)
    {
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(ErroresCargaMasiva.DatosCambiadosDesdeElAnalisis);
        _guardado.Should().BeFalse();
        _escenario.OperacionImportacionRepositorio.VecesDescartado.Should().BeGreaterThan(1, "lo pendiente no puede salir en otro guardado del circuito");
    }
}
