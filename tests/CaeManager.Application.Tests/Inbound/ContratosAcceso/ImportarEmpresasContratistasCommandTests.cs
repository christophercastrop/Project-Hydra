using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DarDeAltaEmpresaContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Xunit;
using AlcanceDatosServiceFalso = CaeManager.Application.Tests.Clientes.AlcanceDatosServiceFalso;
using EmpresaRepositorioFalso = CaeManager.Application.Tests.Clientes.EmpresaRepositorioFalso;
using UnitOfWorkFalso = CaeManager.Application.Tests.Clientes.UnitOfWorkFalso;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Importación masiva de Empresas contratistas (IN-34): cada fila pasa por el alta mínima real
/// (<see cref="DarDeAltaEmpresaContratistaCommandHandler"/>, con su validador delante, como hace <c>ValidationBehavior</c>), y el
/// informe dice qué pasó con cada una. El Tenant lo simula el repositorio falso, como en
/// <see cref="DarDeAltaEmpresaContratistaCommandTests"/>; el aislamiento bajo <c>cae_app_runtime</c> del alta lo prueba
/// <c>AltaEmpresaContratistaBajoRuntimeTests</c>.
/// </summary>
public class ImportarEmpresasContratistasCommandTests
{
    private const string CifLibre = "B10380186";
    private const string CifContraparte = "B10380194";
    private const string CifClienteEmpresarialFueraDeCartera = "B10380236";

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly EmpresaRepositorioFalso _repositorio = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly EmpresasQueryContextFalso _contexto = new();

    public ImportarEmpresasContratistasCommandTests() => _repositorio.TenantPropietarioId = _tenant;

    [Fact]
    public async Task La_fila_incompleta_no_consume_el_CIF_y_se_guarda_la_primera_respuesta_valida()
    {
        var resultado = await ImportarAsync(filas: [
            new(2, CifLibre, "Montajes S.L.", null, "No tiene SPA"),
            new(4, CifLibre, "Montajes S.L.", "43.21", " "),
            new(6, CifLibre, "Montajes S.L.", "43.21", "Prevención Norte")]);

        resultado.Valor.Filas.Select(f => f.Fila).Should().Equal(2, 4, 6);
        resultado.Valor.Filas[0].Motivo.Should().Contain("CNAE");
        resultado.Valor.Filas[1].Motivo.Should().Contain("Organización SPA");
        resultado.Valor.Creadas.Should().Be(1);
        var empresa = _repositorio.Empresas.Should().ContainSingle().Which;
        empresa.Cnae.Should().Be("43.21");
        empresa.OrganizacionSpa.Should().Be("Prevención Norte");
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    private Empresa Sembrar(Empresa empresa, Guid? tenantId = null)
    {
        typeof(EntidadConTenant).GetProperty(nameof(Empresa.TenantId))!.SetValue(empresa, tenantId ?? _tenant);
        _repositorio.Empresas.Add(empresa);
        _contexto.ListaEmpresas.Add(empresa);
        return empresa;
    }

    private Task<Result<InformeImportacionEmpresasContratistas>> ImportarAsync(
        IAlcanceDatosService? alcance = null, IAutorizacionInbound? autorizacion = null, params FilaEmpresaContratistaAImportar[] filas) =>
        ImportarAsync(CancellationToken.None, alEnviar: null, alcance, autorizacion, filas);

    private Task<Result<InformeImportacionEmpresasContratistas>> ImportarAsync(
        CancellationToken cancelacion, Func<DarDeAltaEmpresaContratistaCommand, Error?>? alEnviar, IAlcanceDatosService? alcance,
        IAutorizacionInbound? autorizacion, FilaEmpresaContratistaAImportar[] filas, PuertaAccesoDatos? puerta = null,
        AutoridadCargaMasiva autoridad = AutoridadCargaMasiva.Acotada, AutoridadDeCargaMasiva? efectiva = null)
    {
        _sender = new AltaPorElPipeline(new DarDeAltaEmpresaContratistaCommandHandler(
            _repositorio, _unitOfWork, new AutorizacionInboundQuePermite(), _contexto, new ContratosAccesoQueryContextFalso(),
            alcance ?? new AlcanceDatosServiceFalso(), new GestorCaeDelTenantDeOrigen()))
        {
            AlEnviar = alEnviar
        };
        return new ImportarEmpresasContratistasCommandHandler(
                autorizacion ?? new AutorizacionInboundQuePermite(), _sender, puerta ?? new PuertaAccesoDatos(),
                efectiva ?? new AutoridadDeCargaMasiva(autoridad),
                new CurrentUserServiceFalso(Guid.NewGuid(), "CoordinadorCae", _tenant), new DirectorioUsuariosServiceFalso())
            .Handle(new ImportarEmpresasContratistasCommand(filas), cancelacion);
    }

    [Fact]
    public async Task Si_se_pierde_la_autoridad_masiva_tras_la_primera_fila_se_interrumpe_el_lote()
    {
        var efectiva = new AutoridadDeCargaMasiva(AutoridadCargaMasiva.Acotada);
        var resultado = await ImportarAsync(default, _ => { efectiva.Revocada = true; return null; }, null, null,
            [new(2, CifLibre, "Montajes Moncayo S.L.", "43.21", "No tiene SPA"), new(3, CifContraparte, "Excavaciones Ebro S.L.", "43.21", "No tiene SPA")],
            efectiva: efectiva);
        resultado.Error.Should().Be(ImportarEmpresasContratistasCommandHandler.SinAutoridadCargaMasiva);
        _sender!.Enviadas.Should().Be(1);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Cada_alta_se_envia_dentro_del_lote_de_salud()
    {
        var resultado = await ImportarAsync(filas:
        [
            new FilaEmpresaContratistaAImportar(2, CifLibre, "Montajes Moncayo S.L.", "43.21", "No tiene SPA"),
            new FilaEmpresaContratistaAImportar(3, CifContraparte, "Excavaciones Ebro S.L.", "43.21", "No tiene SPA"),
        ]);

        resultado.EsExitoso.Should().BeTrue();
        _sender!.DentroDelLote.Should().Equal(true, true);
    }

    [Fact]
    public async Task Sin_autoridad_de_carga_masiva_no_se_envia_ninguna_alta()
    {
        // El Gestor CAE tiene la capacidad de gestionar Inbound y da de alta de una en una, pero no importa en bloque.
        var resultado = await ImportarAsync(CancellationToken.None, alEnviar: null, alcance: null, autorizacion: null,
            filas: [new FilaEmpresaContratistaAImportar(2, CifLibre, "Montajes Moncayo S.L.", "43.21", "No tiene SPA")], autoridad: AutoridadCargaMasiva.Ninguna);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(ImportarEmpresasContratistasCommandHandler.SinAutoridadCargaMasiva);
        _sender!.Enviadas.Should().Be(0);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Un_fallo_del_alta_que_no_es_de_la_fila_corta_el_lote_y_es_el_resultado_de_la_importacion()
    {
        // La pestaña quedó con un contexto obsoleto a mitad de lote (GuardaPestanaObsoletaBehavior): valdría igual para todas las
        // filas que faltan, así que no se envían ni se informan como rechazadas.
        var obsoleta = Error.Crear(GuardaPestanaObsoletaBehavior<DarDeAltaEmpresaContratistaCommand, Result<EmpresaContratistaDadaDeAlta>>.CodigoError,
            "La pestaña ya no corresponde a la organización activa.");
        var enviadas = 0;

        var resultado = await ImportarAsync(CancellationToken.None, alEnviar: _ => ++enviadas == 2 ? obsoleta : null,
            alcance: null, autorizacion: null, filas:
            [
                new FilaEmpresaContratistaAImportar(2, CifLibre, "Montajes Moncayo S.L.", "43.21", "No tiene SPA"),
                new FilaEmpresaContratistaAImportar(3, CifContraparte, "Excavaciones Ebro S.L.", "43.21", "No tiene SPA"),
                new FilaEmpresaContratistaAImportar(4, "B10380251", "Delta Montajes S.L.", "43.21", "No tiene SPA"),
            ]);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(obsoleta.Codigo);
        _sender!.Enviadas.Should().Be(2, "la fila 4 ya no se envía");
        _unitOfWork.VecesGuardado.Should().Be(1, "la fila 2, guardada antes del corte, persiste");
    }

    [Fact]
    public void Los_rechazos_de_fila_son_exactamente_los_que_el_alta_minima_devuelve_por_el_CIF_o_la_razon_social() =>
        ImportarEmpresasContratistasCommandHandler.RechazosDeFila.Should().BeEquivalentTo(
        [
            "Empresa.CifDuplicado", "Empresa.CifDeBaja", "Empresa.RazonSocialDuplicada", "Empresa.RazonSocialDeBaja",
            "EmpresaContratista.EsEmpresaPropia",
        ]);

    [Theory]
    [InlineData("Empresa.CifDuplicado")]
    [InlineData("Empresa.CifDeBaja")]
    [InlineData("Empresa.RazonSocialDuplicada")]
    [InlineData("Empresa.RazonSocialDeBaja")]
    [InlineData("EmpresaContratista.EsEmpresaPropia")]
    public async Task Un_rechazo_del_alta_que_es_de_la_fila_no_corta_el_lote_y_la_fila_siguiente_se_envia(string codigo)
    {
        // Entre ellos, el de una Empresa contraparte dada de baja: el alta pide restaurarla y la importación lo dice en su fila.
        var enviadas = 0;

        var resultado = await ImportarAsync(CancellationToken.None,
            alEnviar: _ => ++enviadas == 1 ? Error.Crear(codigo, "Motivo del alta.") : null, alcance: null, autorizacion: null, filas:
            [
                new FilaEmpresaContratistaAImportar(2, CifLibre, "Montajes Moncayo S.L.", "43.21", "No tiene SPA"),
                new FilaEmpresaContratistaAImportar(3, CifContraparte, "Excavaciones Ebro S.L.", "43.21", "No tiene SPA"),
            ]);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Filas.Select(f => (f.Fila, f.Resultado, f.Motivo)).Should().Equal(
            (2, ResultadoFilaEmpresaContratista.Rechazada, "Motivo del alta."),
            (3, ResultadoFilaEmpresaContratista.Creada, null));
        _sender!.Enviadas.Should().Be(2);
    }

    [Fact]
    public async Task Si_quien_importa_cancela_o_se_cierra_el_circuito_no_se_envian_mas_filas()
    {
        FilaEmpresaContratistaAImportar[] filas =
        [
            new(2, CifLibre, "Montajes Moncayo S.L.", "43.21", "No tiene SPA"),
            new(3, CifContraparte, "Excavaciones Ebro S.L.", "43.21", "No tiene SPA"),
        ];
        using var cancelacion = new CancellationTokenSource();

        var importar = () => ImportarAsync(cancelacion.Token, alEnviar: _ => { cancelacion.Cancel(); return null; }, null, null, filas);
        await importar.Should().ThrowAsync<OperationCanceledException>();
        _sender!.Enviadas.Should().Be(1, "la cancelación llega durante la primera fila y la segunda ya no se envía");

        var puerta = new PuertaAccesoDatos();
        var cerrar = default(Task);
        var conCierre = () => ImportarAsync(CancellationToken.None, alEnviar: _ => { cerrar = puerta.CerrarAsync(TimeSpan.FromSeconds(1)); return null; }, null, null,
            [new(2, "B10380251", "Delta Montajes S.L.", "43.21", "No tiene SPA"), new(3, "B10380269", "Gamma Montajes S.L.", "43.21", "No tiene SPA")], puerta);
        await conCierre.Should().ThrowAsync<OperationCanceledException>();
        await cerrar!;
        _sender!.Enviadas.Should().Be(1, "el circuito se cerró durante la primera fila");
    }

    /// <summary>El de la última importación: cuántas altas llegaron a enviarse.</summary>
    private AltaPorElPipeline? _sender;

    [Fact]
    public async Task Sin_la_capacidad_de_gestionar_Inbound_no_envia_ningun_alta_ni_guarda()
    {
        Sembrar(Empresa.CrearComoContraparte("Excavaciones Ebro S.L.", CifContraparte));
        var autorizacion = new AutorizacionQueNiega();

        var resultado = await ImportarAsync(autorizacion: autorizacion, filas: new FilaEmpresaContratistaAImportar(2, CifContraparte, "X", "43.21", "No tiene SPA"));

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);
        autorizacion.Pedidas.Should().Equal(CapacidadInbound.GestionarInbound);
        _sender!.Enviadas.Should().Be(0, "sin capacidad no se lee ninguna fila");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Informa_fila_a_fila_creadas_reutilizadas_invalidas_y_repetidas_en_el_fichero_sin_parar_en_la_primera_rechazada()
    {
        var existente = Sembrar(Empresa.CrearComoContraparte("Excavaciones Ebro S.L.", CifContraparte));

        var resultado = await ImportarAsync(filas:
        [
            new(2, "", "Sin identificación S.L.", "43.21", "No tiene SPA"),
            new(3, $" {CifLibre} ", "Montajes Moncayo S.L.", "43.21", "No tiene SPA"),
            new(4, "B10380187", "CIF con dígito de control erróneo S.L.", "43.21", "No tiene SPA"),
            new(5, CifContraparte, "Otro nombre escrito a mano", "43.21", "No tiene SPA"),
            new(6, CifLibre.ToLowerInvariant(), "Montajes Moncayo repetida S.L.", "43.21", "No tiene SPA"),
            new(7, CifLibre, null, "43.21", "No tiene SPA"),
        ]);

        resultado.EsExitoso.Should().BeTrue();
        var informe = resultado.Valor;
        var creada = _repositorio.Empresas.Single(e => e.Id != existente.Id);
        informe.Filas.Select(f => (f.Fila, f.Resultado, f.EmpresaId)).Should().Equal(
            (2, ResultadoFilaEmpresaContratista.Rechazada, (Guid?)null),
            (3, ResultadoFilaEmpresaContratista.Creada, creada.Id),
            (4, ResultadoFilaEmpresaContratista.Rechazada, null),
            (5, ResultadoFilaEmpresaContratista.Reutilizada, existente.Id),
            (6, ResultadoFilaEmpresaContratista.Rechazada, null),
            (7, ResultadoFilaEmpresaContratista.Rechazada, null));
        informe.Filas[0].Motivo.Should().Be("La identificación fiscal es obligatoria.");
        informe.Filas[2].Motivo.Should().Be(Empresa.MensajeIdentificacionFiscalInvalida);
        informe.Filas[4].Motivo.Should().Be("Esta identificación fiscal ya está en la fila 3 de este fichero.");
        informe.Filas[5].Motivo.Should().Be("Esta identificación fiscal ya está en la fila 3 de este fichero.",
            "el CIF repetido manda antes que la razón social que falta: la fila 3 ya resolvió esa Empresa contratista");
        informe.Filas.Where(f => f.Resultado != ResultadoFilaEmpresaContratista.Rechazada).Should().OnlyContain(f => f.Motivo == null);
        (informe.Creadas, informe.Reutilizadas, informe.Rechazadas).Should().Be((1, 1, 4));
        _sender!.Enviadas.Should().Be(2, "las filas 2 y 4 no pasan la validación del alta y las filas 6 y 7 se resuelven en el fichero: ninguna se envía");
        _repositorio.Empresas.Should().HaveCount(2);
        _unitOfWork.VecesGuardado.Should().Be(1, "solo la fila 3 crea algo; cada alta guarda la suya");
        existente.RazonSocial.Should().Be("Excavaciones Ebro S.L.");
    }

    [Theory]
    [InlineData("b-10.380.186", CifLibre)]
    [InlineData("1234567-l", "01234567L")]
    public async Task Una_identificacion_escrita_con_separadores_o_sin_el_cero_inicial_se_da_de_alta_una_sola_vez(string escrito, string guardado)
    {
        var resultado = await ImportarAsync(filas: [new(2, escrito, "Montajes Moncayo S.L.", "43.21", "No tiene SPA"), new(3, guardado, "Repetida S.L.", "43.21", "No tiene SPA")]);

        var filas = resultado.Valor.Filas;
        filas[0].Resultado.Should().Be(ResultadoFilaEmpresaContratista.Creada);
        filas[0].Cif.Should().Be(escrito, "el informe conserva lo que dice el fichero");
        filas[1].Motivo.Should().Be("Esta identificación fiscal ya está en la fila 2 de este fichero.");
        _repositorio.Empresas.Should().ContainSingle().Which.Cif.Should().Be(guardado);
    }

    [Fact]
    public async Task Una_fila_rechazada_no_reserva_su_CIF_y_la_siguiente_con_ese_CIF_se_da_de_alta()
    {
        var resultado = await ImportarAsync(filas:
        [
            new(2, CifLibre, " ", "43.21", "No tiene SPA"),
            new(3, CifLibre, "Montajes Moncayo S.L.", "43.21", "No tiene SPA"),
        ]);

        resultado.Valor.Filas.Select(f => f.Resultado).Should().Equal(
            ResultadoFilaEmpresaContratista.Rechazada, ResultadoFilaEmpresaContratista.Creada);
        resultado.Valor.Filas[0].Motivo.Should().Be("La razón social es obligatoria.");
    }

    /// <summary>
    /// R2-01: un Cliente empresarial recién dado de alta en Outbound, sin ninguna Relación Empresarial, fuera de la Asignación de
    /// Cartera. Con el predicado anterior entraba como contraparte libre y la fila salía «Reutilizada» con su Id. Activo o dado
    /// de baja, el motivo es el mismo texto y no lleva ningún dato suyo.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_CIF_de_un_Cliente_empresarial_sin_relaciones_fuera_del_alcance_se_rechaza_sin_reutilizarlo_ni_nombrarlo(bool dadoDeBaja)
    {
        var clienteEmpresarialB = Empresa.CrearComoCliente("Beta Cliente empresarial S.A.", CifClienteEmpresarialFueraDeCartera, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        if (dadoDeBaja)
            clienteEmpresarialB.MarcarComoEliminado(Guid.NewGuid());
        Sembrar(clienteEmpresarialB);
        var carteraVacia = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [], empresaIdsVisibles: [], subcontrataIdsVisibles: []);

        var resultado = await ImportarAsync(carteraVacia, filas: new FilaEmpresaContratistaAImportar(2, CifClienteEmpresarialFueraDeCartera, "Nombre escrito a mano S.L.", "43.21", "No tiene SPA"));

        var fila = resultado.Valor.Filas.Should().ContainSingle().Subject;
        fila.Resultado.Should().Be(ResultadoFilaEmpresaContratista.Rechazada);
        fila.EmpresaId.Should().BeNull("el Id de una Empresa que el Gestor CAE no puede elegir no sale de la importación");
        fila.Motivo.Should().Be(DuplicadosEmpresa.ErrorDuplicado(dadaDeBaja: false).Mensaje,
            "el mismo texto esté activa o de baja: lo que responde el alta mínima, y el alta de Empresa de Outbound, ante un CIF repetido");
        fila.Motivo.Should().NotContain(clienteEmpresarialB.RazonSocial).And.NotContain(clienteEmpresarialB.Id.ToString());
        _repositorio.Empresas.Should().ContainSingle();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// R2-01, ronda 3: coincidencia mixta por razón social. Una contraparte de Inbound de baja, que la cartera puede elegir, y un
    /// Cliente empresarial sin relaciones fuera de la cartera con la misma razón social en otras mayúsculas, activo o de baja. El
    /// motivo de la fila es el mismo en los dos casos y no ofrece restaurar.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_una_baja_elegible_y_otra_Empresa_fuera_del_alcance_el_motivo_de_razon_social_es_el_mismo(bool otraDeBaja)
    {
        var bajaElegible = Empresa.CrearComoContraparte("Epsilon Contratista S.L.", CifContraparte);
        bajaElegible.MarcarComoEliminado(Guid.NewGuid());
        Sembrar(bajaElegible);
        var fuera = Empresa.CrearComoCliente("EPSILON CONTRATISTA S.L.", CifClienteEmpresarialFueraDeCartera, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        if (otraDeBaja)
            fuera.MarcarComoEliminado(Guid.NewGuid());
        Sembrar(fuera);
        var carteraVacia = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [], empresaIdsVisibles: [], subcontrataIdsVisibles: []);

        var resultado = await ImportarAsync(carteraVacia, filas: new FilaEmpresaContratistaAImportar(2, "B10380293", "Epsilon Contratista S.L.", "43.21", "No tiene SPA"));

        var fila = resultado.Valor.Filas.Should().ContainSingle().Subject;
        fila.Resultado.Should().Be(ResultadoFilaEmpresaContratista.Rechazada);
        fila.EmpresaId.Should().BeNull();
        fila.Motivo.Should().Be(DuplicadosEmpresa.ErrorRazonSocialDuplicada(dadaDeBaja: false).Mensaje,
            "con una coincidencia fuera de su alcance no se ofrece restaurar, esté esa otra activa o de baja");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Control_con_el_Tenant_entero_el_CIF_de_un_Cliente_empresarial_sin_relaciones_se_reutiliza()
    {
        var clienteEmpresarialB = Sembrar(Empresa.CrearComoCliente("Beta Cliente empresarial S.A.", CifClienteEmpresarialFueraDeCartera, esCritico: false, notas: null, ejecutivoUsuarioId: null));

        var resultado = await ImportarAsync(new AlcanceDatosServiceFalso(), filas: new FilaEmpresaContratistaAImportar(2, CifClienteEmpresarialFueraDeCartera, "Nombre escrito a mano S.L.", "43.21", "No tiene SPA"));

        var fila = resultado.Valor.Filas.Should().ContainSingle().Subject;
        fila.Resultado.Should().Be(ResultadoFilaEmpresaContratista.Reutilizada);
        fila.EmpresaId.Should().Be(clienteEmpresarialB.Id);
    }

    [Fact]
    public async Task El_CIF_de_una_Empresa_de_otro_Tenant_crea_la_del_Tenant_actual_sin_devolver_la_ajena()
    {
        var ajena = Sembrar(Empresa.CrearComoContraparte("Excavaciones Ebro S.L.", CifContraparte), tenantId: Guid.NewGuid());

        var resultado = await ImportarAsync(filas: new FilaEmpresaContratistaAImportar(2, CifContraparte, "Excavaciones Ebro S.L.", "43.21", "No tiene SPA"));

        var fila = resultado.Valor.Filas.Should().ContainSingle().Subject;
        fila.Resultado.Should().Be(ResultadoFilaEmpresaContratista.Creada);
        fila.EmpresaId.Should().NotBeNull().And.NotBe(ajena.Id);
        fila.Motivo.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    // IN-04 (P-2): una fila con el CIF de una Empresa de otro Tenant (también la Empresa propia de un Tenant TEC, o una dada de
    // baja) sale en el informe exactamente igual que una fila con un CIF que no existe en ningún Tenant; solo cambia el Id.
    // Fija la respuesta del handler; el aislamiento entre Tenants lo simula el repositorio falso y lo garantizan
    // EmpresaRepository y la RLS (AltaEmpresaContratistaBajoRuntimeTests), no este test.
    [Theory]
    [InlineData("Contraparte")]
    [InlineData("DadaDeBaja")]
    [InlineData("PropiaDeUnTenantTec")]
    public async Task Una_fila_con_el_CIF_de_otro_Tenant_sale_igual_que_una_con_un_CIF_que_no_existe(string ajena)
    {
        var empresa = ajena == "PropiaDeUnTenantTec"
            ? new Empresa("Excavaciones Ebro S.L.", CifContraparte)
            : Empresa.CrearComoContraparte("Excavaciones Ebro S.L.", CifContraparte);
        if (ajena == "DadaDeBaja")
            empresa.MarcarComoEliminado(Guid.NewGuid());
        Sembrar(empresa, tenantId: Guid.NewGuid());
        var sinNingunaEmpresa = new ImportarEmpresasContratistasCommandTests();
        var fila = new FilaEmpresaContratistaAImportar(2, CifContraparte, "Excavaciones Ebro S.L.", "43.21", "No tiene SPA");

        var resultado = await ImportarAsync(filas: fila);
        var control = await sinNingunaEmpresa.ImportarAsync(filas: fila);

        resultado.EsExitoso.Should().Be(control.EsExitoso).And.BeTrue();
        var importada = resultado.Valor.Filas.Should().ContainSingle().Subject;
        var deControl = control.Valor.Filas.Should().ContainSingle().Subject;
        importada.Resultado.Should().Be(ResultadoFilaEmpresaContratista.Creada);
        (importada with { EmpresaId = null }).Should().Be(deControl with { EmpresaId = null });
        importada.EmpresaId.Should().NotBeNull().And.NotBe(empresa.Id);
        _unitOfWork.VecesGuardado.Should().Be(sinNingunaEmpresa._unitOfWork.VecesGuardado);
    }

    [Fact]
    public void El_validador_rechaza_un_fichero_vacio_y_uno_por_encima_del_tope()
    {
        var validador = new ImportarEmpresasContratistasCommandValidator();
        static FilaEmpresaContratistaAImportar[] Filas(int n) =>
            [.. Enumerable.Range(2, n).Select(i => new FilaEmpresaContratistaAImportar(i, CifLibre, "Montajes Moncayo S.L.", "43.21", "No tiene SPA"))];

        validador.Validate(new ImportarEmpresasContratistasCommand([])).Errors.Select(e => e.ErrorMessage)
            .Should().Equal("El fichero no tiene ninguna Empresa contratista que importar.");
        validador.Validate(new ImportarEmpresasContratistasCommand(Filas(ImportarEmpresasContratistasCommand.MaximoFilas + 1)))
            .Errors.Select(e => e.ErrorMessage).Should().Equal("El fichero supera el máximo de 1000 filas por importación.");
        validador.Validate(new ImportarEmpresasContratistasCommand(Filas(ImportarEmpresasContratistasCommand.MaximoFilas)))
            .IsValid.Should().BeTrue();
        validador.Validate(new ImportarEmpresasContratistasCommand([new(2, CifLibre, "Montajes Moncayo S.L.", "43.21", "No tiene SPA"), null!]))
            .Errors.Select(e => e.ErrorMessage).Should().Equal("El fichero trae una fila vacía.");
    }

    /// <summary>
    /// Lo que hace MediatR con el alta de cada fila: su validador (<c>ValidationBehavior</c>, que lanza) y su handler real. No
    /// atiende ninguna otra petición: la importación no envía nada más.
    /// </summary>
    private sealed class AltaPorElPipeline(DarDeAltaEmpresaContratistaCommandHandler alta) : ISender
    {
        public int Enviadas { get; private set; }

        /// <summary>Si cada alta se envió dentro del ámbito de lote de la ventana de salud.</summary>
        public List<bool> DentroDelLote { get; } = [];

        /// <summary>
        /// Se llama al enviar cada alta, antes de atenderla. Si devuelve un error, el alta responde con él sin llegar a su handler,
        /// como haría un behavior del pipeline (la guarda de pestaña obsoleta, el gate comercial).
        /// </summary>
        public Func<DarDeAltaEmpresaContratistaCommand, Error?>? AlEnviar { get; init; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            var comando = request as DarDeAltaEmpresaContratistaCommand ?? throw new NotSupportedException(request.GetType().Name);
            Enviadas++;
            DentroDelLote.Add(AmbitoLoteDeSalud.Activo);
            if (AlEnviar?.Invoke(comando) is { } error)
                return (TResponse)(object)Result.Fallo<EmpresaContratistaDadaDeAlta>(error);
            await new DarDeAltaEmpresaContratistaCommandValidator().ValidateAndThrowAsync(comando, cancellationToken);
            return (TResponse)(object)await alta.Handle(comando, cancellationToken);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class GestorCaeDelTenantDeOrigen : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("GestorCae");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(PapelActivo.TenantDeOrigen);
    }

    private sealed class AutoridadDeCargaMasiva(AutoridadCargaMasiva autoridad) : IAutorizacionEscrituraEfectiva
    {
        public bool Revocada { get; set; }
        public Task<bool> EsActoDeAdministradorAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(autoridad == AutoridadCargaMasiva.Total);

        public Task<AutoridadCargaMasiva> ObtenerAutoridadCargaMasivaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Revocada ? AutoridadCargaMasiva.Ninguna : autoridad);
    }

    private sealed class AutorizacionQueNiega : IAutorizacionInbound
    {
        public List<CapacidadInbound> Pedidas { get; } = [];

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            Pedidas.Add(capacidad);
            return Task.FromResult(false);
        }
    }
}
