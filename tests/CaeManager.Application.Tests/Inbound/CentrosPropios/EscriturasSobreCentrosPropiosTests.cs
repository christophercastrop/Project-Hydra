using CaeManager.Application.Centros.Commands.EditarCentro;
using CaeManager.Application.Centros.Commands.RestaurarCentro;
using CaeManager.Application.Clientes.Commands.EliminarCliente;
using CaeManager.Application.Clientes.Commands.EliminarClientes;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Commands.EliminarEmpresa;
using CaeManager.Application.Empresas.Commands.EliminarEmpresas;
using CaeManager.Application.Subcontratas.Commands.EliminarSubcontrata;
using CaeManager.Application.Subcontratas.Commands.EliminarSubcontratas;
using CaeManager.Application.Tests.Centros;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Empresas;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using Xunit;
using EmpresaRepositorioFalso = CaeManager.Application.Tests.Clientes.EmpresaRepositorioFalso;

namespace CaeManager.Application.Tests.Inbound.CentrosPropios;

/// <summary>
/// Las demás escrituras que pueden romper lo que garantiza el alta de un Centro propio (issue 748): dar de baja su Empresa
/// titular, renombrarlo y restaurarlo. Todas comprueban y guardan bajo el candado de Empresa propia, también las de un Centro de
/// un Cliente empresarial. El candado real se prueba en <c>PuertaLineaInboundBajoRuntimeTests</c> (integración).
/// </summary>
public class EscriturasSobreCentrosPropiosTests
{
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly EmpresaRepositorioFalso _repositorioEmpresas = new();
    private readonly CentroRepositorioFalso _centros = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly LimitesDePrueba.CandadoEnMemoria _candado;
    private readonly Empresa _propia;
    private readonly Empresa _cliente;
    private Action? _alTomarElCandado;

    public EscriturasSobreCentrosPropiosTests()
    {
        _propia = TenantDeEntidad.Fijar(new Empresa("Bodegas del Ebro S.L.", "B10380202"), _tenant);
        _cliente = TenantDeEntidad.Fijar(Empresa.CrearComoCliente("Conservas Jalón S.A.", "B10380186", false, null, null), _tenant);
        _empresas.ListaEmpresas.AddRange([_propia, _cliente]);
        _repositorioEmpresas.Empresas.AddRange([_propia, _cliente]);
        _candado = new() { AlTomarlo = () => _alTomarElCandado?.Invoke() };
    }

    private CaeManager.Application.Empresas.LimiteEmpresaPropia Limite => LimitesDePrueba.Sobre(_empresas, new(), _tenant, _candado);

    private static IInvalidadorAlcance Invalidador(IAlcanceDatosService alcance) =>
        alcance as IInvalidadorAlcance ?? new InvalidadorAlcanceInerte();

    // ---- Bajas de la Empresa propia

    /// <summary>Las seis vías por las que se da de baja una Empresa.</summary>
    public static TheoryData<string> Bajas =>
        ["Empresa", "Empresas", "Cliente", "Clientes", "Subcontrata", "Subcontratas"];

    public static TheoryData<string> BajasEnLote => ["Empresas", "Clientes", "Subcontratas"];

    /// <param name="antes">Solo en lote: los que van delante de <paramref name="id"/> en la selección.</param>
    /// <returns>Si la baja ha ocurrido y, si no, el motivo que lee la persona.</returns>
    private async Task<(bool Eliminada, string? Motivo)> DarDeBajaAsync(
        string via, Guid id, IAlcanceDatosService? alcanceDado = null, params Guid[] antes)
    {
        Guid[] lote = [.. antes, id];
        var alcance = alcanceDado ?? new AlcanceDatosServiceFalso();
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid());
        var invalidador = Invalidador(alcance);
        switch (via)
        {
            case "Empresa":
                return Unitaria(await new EliminarEmpresaCommandHandler(_repositorioEmpresas, alcance, _unidad, usuario, Limite, invalidador)
                    .Handle(new(id), default));
            case "Cliente":
                return Unitaria(await new EliminarClienteCommandHandler(_repositorioEmpresas, alcance, _unidad, usuario, Limite, invalidador)
                    .Handle(new(id), default));
            case "Subcontrata":
                return Unitaria(await new EliminarSubcontrataCommandHandler(_repositorioEmpresas, alcance, _unidad, usuario, Limite, invalidador)
                    .Handle(new(id), default));
            case "Empresas":
                return Lote(await new EliminarEmpresasCommandHandler(_repositorioEmpresas, alcance, _unidad, usuario, Limite, invalidador)
                    .Handle(new(lote), default));
            case "Clientes":
                return Lote(await new EliminarClientesCommandHandler(_repositorioEmpresas, alcance, _unidad, usuario, Limite, invalidador)
                    .Handle(new(lote), default));
            case "Subcontratas":
                return Lote(await new EliminarSubcontratasCommandHandler(_repositorioEmpresas, alcance, _unidad, usuario, Limite, invalidador)
                    .Handle(new(lote), default));
            default:
                throw new ArgumentOutOfRangeException(nameof(via));
        }

        static (bool, string?) Unitaria(Result r) => (r.EsExitoso, r.EsFallido ? r.Error.Mensaje : null);
        (bool, string?) Lote(Result<ResultadoEliminacionLoteDto> r) => (r.Valor.Eliminados == lote.Length, r.Valor.Errores.SingleOrDefault());
    }

    [Theory]
    [MemberData(nameof(Bajas))]
    public async Task El_Centro_que_un_alta_confirma_mientras_la_baja_espera_el_candado_impide_dar_de_baja_la_Empresa_propia(string via)
    {
        _alTomarElCandado = () => _repositorioEmpresas.IdsConCentrosActivos.Add(_propia.Id);

        var (eliminada, motivo) = await DarDeBajaAsync(via, _propia.Id);

        eliminada.Should().BeFalse();
        motivo.Should().Contain("centros");
        _propia.EstaEliminado.Should().BeFalse();
        _candado.Ejecuciones.Should().Be(1);
    }

    /// <summary>
    /// La primera lectura no ve la Empresa propia, que está en la Papelera. Antes de que la baja la relea, otra persona la
    /// restaura y otra crea un Centro: si no verla bastara para saltarse el candado, las dos podrían confirmar a la vez.
    /// </summary>
    [Theory]
    [MemberData(nameof(Bajas))]
    public async Task Una_Empresa_propia_restaurada_despues_de_no_encontrarla_se_da_de_baja_bajo_el_candado(string via)
    {
        _propia.MarcarComoEliminado(Guid.NewGuid());
        _alTomarElCandado = () =>
        {
            _propia.Restaurar();
            _repositorioEmpresas.IdsConCentrosActivos.Add(_propia.Id);
        };

        var (eliminada, motivo) = await DarDeBajaAsync(via, _propia.Id);

        _candado.Ejecuciones.Should().Be(1);
        eliminada.Should().BeFalse();
        motivo.Should().Contain("centros");
        _propia.EstaEliminado.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(BajasEnLote))]
    public async Task En_un_lote_la_Empresa_propia_toma_el_candado_aunque_no_sea_la_primera(string via)
    {
        _alTomarElCandado = () => _repositorioEmpresas.IdsConCentrosActivos.Add(_propia.Id);

        (await DarDeBajaAsync(via, _propia.Id, null, _cliente.Id)).Motivo.Should().Contain("centros");

        _candado.Ejecuciones.Should().Be(1);
        (_cliente.EstaEliminado, _propia.EstaEliminado).Should().Be((true, false));
    }

    [Theory]
    [MemberData(nameof(BajasEnLote))]
    public async Task En_un_lote_una_Empresa_que_no_aparece_toma_el_candado_aunque_las_demas_no_sean_la_propia(string via)
    {
        _propia.MarcarComoEliminado(Guid.NewGuid());
        _alTomarElCandado = () =>
        {
            _propia.Restaurar();
            _repositorioEmpresas.IdsConCentrosActivos.Add(_propia.Id);
        };

        (await DarDeBajaAsync(via, _propia.Id, null, _cliente.Id)).Motivo.Should().Contain("centros");

        _candado.Ejecuciones.Should().Be(1);
        (_cliente.EstaEliminado, _propia.EstaEliminado).Should().Be((true, false));
    }

    [Theory]
    [MemberData(nameof(Bajas))]
    public async Task Sin_Centros_la_Empresa_propia_se_da_de_baja_y_se_guarda_con_el_candado_tomado(string via)
    {
        _unidad.AlGuardar = () => _candado.Dentro.Should().BeTrue("se guarda con el candado tomado");

        (await DarDeBajaAsync(via, _propia.Id)).Eliminada.Should().BeTrue();

        _propia.EstaEliminado.Should().BeTrue();
        _unidad.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(Bajas))]
    public async Task Un_alcance_revocado_mientras_se_espera_el_candado_no_da_de_baja_la_Empresa_propia(string via)
    {
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        await alcance.ObtenerClienteIdsVisiblesAsync(); // lo que el circuito ya tenía memorizado
        _alTomarElCandado = alcance.Revocar;

        (await DarDeBajaAsync(via, _propia.Id, alcance)).Eliminada.Should().BeFalse();

        _propia.EstaEliminado.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Bajas))]
    public async Task La_baja_de_otra_Empresa_tambien_toma_el_candado_que_comparte_con_el_alta_de_sus_Vehiculos(string via)
    {
        _unidad.AlGuardar = () => _candado.Dentro.Should().BeTrue("se guarda con el candado tomado");

        (await DarDeBajaAsync(via, _cliente.Id)).Eliminada.Should().BeTrue();

        _candado.Ejecuciones.Should().Be(1);
    }

    /// <summary>Con Centros nada cambia para las demás Empresas: solo las bajas de Cliente miraban ya si la Empresa es titular de Centros.</summary>
    [Theory]
    [InlineData("Empresa")]
    [InlineData("Empresas")]
    [InlineData("Subcontrata")]
    [InlineData("Subcontratas")]
    public async Task La_baja_de_otra_Empresa_con_Centros_sigue_como_estaba(string via)
    {
        _repositorioEmpresas.IdsConCentrosActivos.Add(_cliente.Id);

        (await DarDeBajaAsync(via, _cliente.Id)).Eliminada.Should().BeTrue();
    }

    // ---- Bajas de una Empresa con Vehículos

    /// <summary>El Vehículo se confirma mientras la baja espera el candado: si mirase antes de tomarlo, no lo vería.</summary>
    [Theory]
    [MemberData(nameof(Bajas))]
    public async Task Una_Empresa_con_Vehiculos_no_se_da_de_baja_por_ninguna_via(string via)
    {
        _alTomarElCandado = () => _repositorioEmpresas.IdsConVehiculos.Add(_cliente.Id);

        var (eliminada, motivo) = await DarDeBajaAsync(via, _cliente.Id);

        eliminada.Should().BeFalse();
        motivo.Should().Contain("vehículos");
        _cliente.EstaEliminado.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(BajasEnLote))]
    public async Task En_un_lote_solo_se_conserva_la_Empresa_con_Vehiculos_y_se_dice_cual(string via)
    {
        _repositorioEmpresas.IdsConVehiculos.Add(_cliente.Id);

        (await DarDeBajaAsync(via, _cliente.Id, null, _propia.Id)).Motivo.Should().Be("Conservas Jalón S.A.: tiene vehículos.");

        (_propia.EstaEliminado, _cliente.EstaEliminado).Should().Be((true, false));
    }

    // ---- Renombrar

    private Centro Sembrar(Empresa titular, string nombre, bool eliminado = false, Empresa? empresa = null)
    {
        var centro = TenantDeEntidad.Fijar(new Centro(titular.Id, (empresa ?? _propia).Id, nombre), _tenant);
        if (eliminado)
            centro.MarcarComoEliminado(Guid.NewGuid());
        _centros.Centros.Add(centro);
        return centro;
    }

    private Task<Result> RenombrarAsync(Centro centro, string nombre, IAlcanceDatosService? alcanceDado = null)
    {
        var alcance = alcanceDado ?? new AlcanceDatosServiceFalso();
        return new EditarCentroCommandHandler(_centros, alcance, _unidad, _empresas, Limite, Invalidador(alcance))
            .Handle(new EditarCentroCommand(centro.Id, nombre, null, null, null, null), CancellationToken.None);
    }

    [Fact]
    public async Task Renombrar_un_Centro_propio_detecta_el_nombre_que_otra_alta_confirma_mientras_espera()
    {
        var centro = Sembrar(_propia, "Nave sur");
        _alTomarElCandado = () => Sembrar(_propia, "Nave norte");

        (await RenombrarAsync(centro, " nave NORTE ")).Error.Mensaje.Should().Be("Tu organización ya tiene un centro con este nombre.");

        centro.Nombre.Should().Be("Nave sur");
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Renombrar_un_Centro_propio_compara_sin_espacios_y_guarda_con_el_candado_tomado()
    {
        var consultados = new List<string>();
        var centros = new NombresConsultados(_centros, consultados);
        var centro = Sembrar(_propia, "Nave sur");
        _unidad.AlGuardar = () => _candado.Dentro.Should().BeTrue("se guarda con el candado tomado");

        var resultado = await new EditarCentroCommandHandler(
                centros, new AlcanceDatosServiceFalso(), _unidad, _empresas, Limite, new InvalidadorAlcanceInerte())
            .Handle(new EditarCentroCommand(centro.Id, " Nave este ", null, null, null, null), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        // La base compara el texto tal cual llega: con espacios, «Nave este» y « Nave este » serían dos nombres.
        consultados.Should().Equal("Nave este");
        _candado.Ejecuciones.Should().Be(1);
    }

    [Fact]
    public async Task Un_alcance_revocado_mientras_se_espera_el_candado_no_renombra_el_Centro_propio()
    {
        var centro = Sembrar(_propia, "Nave sur");
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        _alTomarElCandado = alcance.Revocar;

        (await RenombrarAsync(centro, "Nave este", alcance)).Error.Codigo.Should().Be("Centro.NoEncontrado");

        centro.Nombre.Should().Be("Nave sur");
    }

    /// <summary>
    /// Los dos Centros ya se llaman igual: corregir el contacto de uno no lo empeora. Sin el candado, tampoco espera a una
    /// importación en curso. Cambiar solo mayúsculas o espacios de los extremos es conservar el nombre.
    /// </summary>
    [Theory]
    [InlineData(true, "Nave norte")]
    [InlineData(true, " nave NORTE ")]
    [InlineData(false, "Nave norte")]
    [InlineData(false, " nave NORTE ")]
    public async Task Un_Centro_repetido_se_edita_sin_cambiarle_el_nombre_y_sin_tomar_el_candado(bool propio, string nombre)
    {
        var centro = Sembrar(propio ? _propia : _cliente, "Nave norte");
        Sembrar(propio ? _propia : _cliente, "Nave norte");
        var alcance = new AlcanceDatosServiceFalso();

        var resultado = await new EditarCentroCommandHandler(_centros, alcance, _unidad, _empresas, Limite, Invalidador(alcance))
            .Handle(new EditarCentroCommand(centro.Id, nombre, null, null, "Marta, 600 000 000", null), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        (centro.Nombre, centro.Contacto).Should().Be((nombre.Trim(), "Marta, 600 000 000"));
        (_candado.Ejecuciones, _unidad.VecesGuardado).Should().Be((0, 1));
    }

    [Fact]
    public async Task Sin_cambiar_el_nombre_tampoco_se_edita_un_Centro_con_una_version_anterior_ni_fuera_del_alcance()
    {
        var centro = Sembrar(_cliente, "Planta 1");
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        Task<Result> EditarAsync(Guid version) =>
            new EditarCentroCommandHandler(_centros, alcance, _unidad, _empresas, Limite, Invalidador(alcance))
                .Handle(new EditarCentroCommand(centro.Id, "Planta 1", null, null, "Marta", null, version), CancellationToken.None);

        (await EditarAsync(Guid.NewGuid())).EsFallido.Should().BeTrue("otra persona lo cambió después de abrirlo");
        alcance.Revocar();
        (await EditarAsync(centro.Version)).Error.Codigo.Should().Be("Centro.NoEncontrado");

        (centro.Contacto, _unidad.VecesGuardado).Should().Be((null, 0));
    }

    [Fact]
    public async Task Renombrar_el_Centro_de_un_Cliente_empresarial_guarda_con_el_candado_tomado()
    {
        _unidad.AlGuardar = () => _candado.Dentro.Should().BeTrue("se guarda con el candado tomado");

        (await RenombrarAsync(Sembrar(_cliente, "Planta 1"), "Planta 2")).EsExitoso.Should().BeTrue();

        (_candado.Ejecuciones, _unidad.VecesGuardado).Should().Be((1, 1));
    }

    [Fact]
    public async Task Renombrar_el_Centro_de_un_Cliente_empresarial_detecta_el_nombre_confirmado_mientras_espera()
    {
        var centro = Sembrar(_cliente, "Planta 1");
        _alTomarElCandado = () => Sembrar(_cliente, "Planta 2");

        (await RenombrarAsync(centro, " planta 2 ")).Error.Mensaje.Should().Be("Este Cliente ya tiene un centro con este nombre.");

        centro.Nombre.Should().Be("Planta 1");
        _unidad.VecesGuardado.Should().Be(0);
    }

    // ---- Restaurar

    private Task<Result> RestaurarAsync(Centro centro, IAlcanceDatosService? alcanceDado = null)
    {
        var alcance = alcanceDado ?? new AlcanceDatosServiceFalso();
        return new RestaurarCentroCommandHandler(
                new CentrosQueryContextFalso(), new TenantActualFijo(_tenant), alcance, _unidad,
                new AltaAcreditacionesPlataformaServiceFalso(), new SerializacionAltasAcreditacionEmpresaFalsa(),
                _centros, Invalidador(alcance), _empresas, Limite)
            .Handle(new RestaurarCentroCommand(centro.Id), CancellationToken.None);
    }

    [Fact]
    public async Task Restaurar_un_Centro_propio_detecta_el_nombre_que_otra_alta_confirma_mientras_espera()
    {
        var centro = Sembrar(_propia, "Nave norte", eliminado: true);
        _alTomarElCandado = () => Sembrar(_propia, "Nave norte");

        (await RestaurarAsync(centro)).Error.Codigo.Should().Be("Centro.NombreDuplicado");

        centro.EstaEliminado.Should().BeTrue();
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Restaurar_un_Centro_propio_exige_que_su_Empresa_siga_activa_bajo_el_candado()
    {
        var centro = Sembrar(_propia, "Nave norte", eliminado: true);
        _alTomarElCandado = () => _propia.MarcarComoEliminado(Guid.NewGuid());

        (await RestaurarAsync(centro)).Error.Codigo.Should().Be("Centro.EmpresaPropiaDadaDeBaja");

        centro.EstaEliminado.Should().BeTrue();
    }

    [Fact]
    public async Task Un_alcance_revocado_mientras_se_espera_el_candado_no_restaura_el_Centro_propio()
    {
        var centro = Sembrar(_propia, "Nave norte", eliminado: true);
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        _alTomarElCandado = alcance.Revocar;

        (await RestaurarAsync(centro, alcance)).Error.Codigo.Should().Be("Centro.NoEncontrado");

        centro.EstaEliminado.Should().BeTrue();
    }

    [Fact]
    public async Task Sin_conflicto_el_Centro_propio_se_restaura_con_el_candado_tomado()
    {
        var centro = Sembrar(_propia, "Nave norte", eliminado: true);
        _unidad.AlGuardar = () => _candado.Dentro.Should().BeTrue("se guarda con el candado tomado");

        (await RestaurarAsync(centro)).EsExitoso.Should().BeTrue();

        centro.EstaEliminado.Should().BeFalse();
    }

    [Theory]
    [InlineData("nombre", "Centro.NombreDuplicado")]
    [InlineData("titular", "Centro.EmpresaDadaDeBaja")]
    [InlineData("empresa", "Centro.EmpresaDadaDeBaja")]
    public async Task Restaurar_el_Centro_de_un_Cliente_empresarial_ve_lo_que_otra_operacion_confirma_mientras_espera(
        string cambio, string codigo)
    {
        var contratista = TenantDeEntidad.Fijar(Empresa.CrearComoCliente("Montajes Huerva S.L.", "B87654323", false, null, null), _tenant);
        _empresas.ListaEmpresas.Add(contratista);
        var centro = Sembrar(_cliente, "Planta 1", eliminado: true, contratista);
        _alTomarElCandado = () =>
        {
            if (cambio == "nombre")
                Sembrar(_cliente, "Planta 1");
            else
                (cambio == "titular" ? _cliente : contratista).MarcarComoEliminado(Guid.NewGuid());
        };

        (await RestaurarAsync(centro)).Error.Codigo.Should().Be(codigo);

        _candado.Ejecuciones.Should().Be(1);
        centro.EstaEliminado.Should().BeTrue();
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Restaurar_un_Centro_propio_exige_tambien_activa_la_otra_Empresa_del_Centro()
    {
        var centro = Sembrar(_propia, "Nave norte", eliminado: true, _cliente);
        _cliente.MarcarComoEliminado(Guid.NewGuid());

        (await RestaurarAsync(centro)).Error.Codigo.Should().Be("Centro.EmpresaDadaDeBaja");

        centro.EstaEliminado.Should().BeTrue();
    }

    [Fact]
    public async Task Sin_conflicto_el_Centro_de_un_Cliente_empresarial_se_restaura_con_el_candado_tomado()
    {
        var centro = Sembrar(_cliente, "Planta 1", eliminado: true);
        _unidad.AlGuardar = () => _candado.Dentro.Should().BeTrue("se guarda con el candado tomado");

        (await RestaurarAsync(centro)).EsExitoso.Should().BeTrue();

        centro.EstaEliminado.Should().BeFalse();
    }

    /// <summary>Anota el nombre con el que se pregunta: la base compara el texto tal cual llega, sin recortarlo.</summary>
    private sealed class NombresConsultados(ICentroRepository interno, List<string> nombres) : ICentroRepository
    {
        public Task<bool> ExisteConNombreEnClienteAsync(
            Guid clienteId, string nombre, Guid? excluirId = null, CancellationToken cancellationToken = default)
        {
            nombres.Add(nombre);
            return interno.ExisteConNombreEnClienteAsync(clienteId, nombre, excluirId, cancellationToken);
        }

        public Task GuardarBajasAsync(
            IReadOnlyCollection<Guid> ids, Func<CancellationToken, Task> guardar, CancellationToken cancellationToken) =>
            interno.GuardarBajasAsync(ids, guardar, cancellationToken);

        public Task<Centro?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            interno.ObtenerPorIdAsync(id, cancellationToken);

        public Task<Centro?> ObtenerIncluidoEliminadoActualizadoAsync(
            Guid id, Guid? tenantId, CancellationToken cancellationToken = default) =>
            interno.ObtenerIncluidoEliminadoActualizadoAsync(id, tenantId, cancellationToken);

        public Task<IReadOnlyList<Centro>> ListarActualizadosAsync(CancellationToken cancellationToken = default) =>
            interno.ListarActualizadosAsync(cancellationToken);

        public void Agregar(Centro centro) => interno.Agregar(centro);
    }
}
