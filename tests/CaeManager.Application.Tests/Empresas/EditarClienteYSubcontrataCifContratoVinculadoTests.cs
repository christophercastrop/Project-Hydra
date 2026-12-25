using CaeManager.Application.Clientes.Commands.EditarCliente;
using CaeManager.Application.Empresas;
using CaeManager.Application.Subcontratas.Commands.EditarSubcontrata;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Subcontratas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Empresas;

/// <summary>
/// DECISION_LOG 2026-12-05, cerrado en las otras dos entradas que escriben el CIF de la misma Empresa:
/// <see cref="EditarClienteCommandHandler"/> y <see cref="EditarSubcontrataCommandHandler"/> rechazan cambiar el CIF de la
/// Empresa contratista de un contrato de acceso vinculado y no finalizado, con el mismo puerto
/// (<see cref="IUsoCifEmpresaContratista"/>) y el mismo error que <c>EditarEmpresaCommand</c>
/// (<see cref="EditarEmpresaCifContratoVinculadoTests"/>, que cubre el criterio estado por estado). Aquí se fija la
/// cableada de cada handler: pregunta solo si el CIF cambia, después de la cartera, la versión y los duplicados, sin
/// guardar ni tocar la Empresa si rechaza, y falla cerrado sin el puerto.
/// </summary>
public class EditarClienteYSubcontrataCifContratoVinculadoTests
{
    public const string Cliente = "EditarCliente";
    public const string Subcontrata = "EditarSubcontrata";

    private const string CifActual = "P1234567D";
    private const string CifNuevo = "B12345674";
    private const string RazonSocial = "Empresa contratista S.L.";

    private static readonly DateOnly Hoy = DateOnly.FromDateTime(DateTime.UtcNow);

    private readonly EmpresaRepositorioFalso _repo = new();
    private readonly UnitOfWorkFalso _unidad = new();

    [Theory]
    [InlineData(Cliente)]
    [InlineData(Subcontrata)]
    public async Task Cambiar_el_CIF_con_un_contrato_vinculado_sin_finalizar_se_rechaza_sin_guardar_ni_tocar_la_Empresa(string comando)
    {
        var empresa = Editable(comando);
        var puerto = new UsoCifEmpresaContratistaEnMemoria(ContratoVinculado(empresa.Id));

        var resultado = await Ejecutar(comando, empresa, puerto, CifNuevo, razonSocial: "Renombrada S.L.");

        resultado.Error!.Codigo.Should().Be("Empresa.CifConContratoVinculado", "el mismo error que EditarEmpresaCommand");
        resultado.Error.Mensaje.Should().NotContainAny("Tenant", "TEC", "TCE", "Inbound");
        _unidad.VecesGuardado.Should().Be(0);
        empresa.Cif.Should().Be(CifActual);
        empresa.RazonSocial.Should().Be(RazonSocial, "el rechazo llega antes de escribir nada en la Empresa");
        puerto.Preguntados.Should().Equal([empresa.Id]);
    }

    [Theory]
    [InlineData(Cliente)]
    [InlineData(Subcontrata)]
    public async Task El_CIF_de_una_subcontratista_de_un_contrato_con_limites_se_rechaza_sin_guardar(string comando)
    {
        var empresa = Editable(comando);
        var puerto = new UsoCifEmpresaContratistaEnMemoria(ConSubcontratistaYLimite(empresa.Id));

        var resultado = await Ejecutar(comando, empresa, puerto, CifNuevo);

        resultado.Error!.Codigo.Should().Be("Empresa.CifDeSubcontratistaConLimite");
        resultado.Error.Mensaje.Should().Contain("quita los límites").And.NotContainAny("Tenant", "TEC", "TCE", "Inbound");
        _unidad.VecesGuardado.Should().Be(0);
        empresa.Cif.Should().Be(CifActual);
    }

    // Con el contrato suspendido los límites no se pueden cambiar: proponerlo sin decir el primer paso no lleva a ninguna parte.
    [Theory]
    [InlineData("es-ES", "suspendido", "reanudarlo")]
    [InlineData("ca-ES", "suspès", "repren")]
    public void Los_avisos_que_proponen_cambiar_el_limite_dicen_que_antes_hay_que_reanudar_el_contrato(
        string idioma, string estado, string paso)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(idioma);

            DuplicadosEmpresa.ErrorCifSuperaLimite().Mensaje.Should().Contain(estado).And.Contain(paso);
            DuplicadosEmpresa.ErrorCifDeSubcontratistaConLimite().Mensaje.Should().Contain(estado).And.Contain(paso);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData(Cliente)]
    [InlineData(Subcontrata)]
    public async Task Con_el_contrato_vinculado_finalizado_el_CIF_se_cambia(string comando)
    {
        var empresa = Editable(comando);
        var contrato = ContratoVinculado(empresa.Id);
        contrato.Finalizar(Hoy.AddDays(-1));
        var puerto = new UsoCifEmpresaContratistaEnMemoria(contrato);

        var resultado = await Ejecutar(comando, empresa, puerto, CifNuevo);

        resultado.EsExitoso.Should().BeTrue();
        _unidad.VecesGuardado.Should().Be(1);
        empresa.Cif.Should().Be(CifNuevo);
        puerto.Preguntados.Should().Equal([empresa.Id], "el control positivo de que el CIF cambia y se pregunta");
    }

    [Theory]
    [InlineData(Cliente, CifActual)]
    [InlineData(Cliente, " p1234567d ")]
    [InlineData(Subcontrata, CifActual)]
    [InlineData(Subcontrata, " p1234567d ")]
    public async Task Editar_sin_cambiar_el_CIF_se_permite_sin_preguntar(string comando, string cif)
    {
        var empresa = Editable(comando);
        var puerto = new UsoCifEmpresaContratistaEnMemoria(ContratoVinculado(empresa.Id));

        var resultado = await Ejecutar(comando, empresa, puerto, cif, razonSocial: "Renombrada S.L.");

        resultado.EsExitoso.Should().BeTrue();
        empresa.RazonSocial.Should().Be("Renombrada S.L.");
        puerto.Preguntados.Should().BeEmpty("solo un cambio de CIF consulta los contratos de acceso");
    }

    [Theory]
    [InlineData(Cliente, "Cliente.NoEncontrado")]
    [InlineData(Subcontrata, "Subcontrata.NoEncontrada")]
    public async Task Fuera_de_la_cartera_no_encuentra_la_Empresa_ni_pregunta_por_sus_contratos(string comando, string codigo)
    {
        var empresa = Editable(comando);
        var puerto = new UsoCifEmpresaContratistaEnMemoria(ContratoVinculado(empresa.Id));
        var fueraDeCartera = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [], subcontrataIdsVisibles: [], subcontrataIdsParaGestion: []);

        var resultado = await Ejecutar(comando, empresa, puerto, CifNuevo, alcance: fueraDeCartera);

        resultado.Error!.Codigo.Should().Be(codigo, "sin filtrar que la Empresa existe ni que tiene contratos");
        puerto.Preguntados.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(Cliente)]
    [InlineData(Subcontrata)]
    public async Task Una_version_desfasada_se_rechaza_antes_de_preguntar(string comando)
    {
        var empresa = Editable(comando);
        var puerto = new UsoCifEmpresaContratistaEnMemoria(ContratoVinculado(empresa.Id));

        var resultado = await Ejecutar(comando, empresa, puerto, CifNuevo, version: Guid.NewGuid());

        resultado.Error!.Codigo.Should().NotBe("Empresa.CifConContratoVinculado");
        puerto.Preguntados.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(Cliente, "Cliente.CifDuplicado")]
    [InlineData(Subcontrata, "Subcontrata.CifDuplicado")]
    public async Task Un_CIF_nuevo_de_otra_Empresa_da_el_duplicado_antes_de_preguntar(string comando, string codigo)
    {
        var empresa = Editable(comando);
        _repo.Agregar(Empresa.CrearComoCliente("Otra S.L.", CifNuevo, false, null, null));
        var puerto = new UsoCifEmpresaContratistaEnMemoria(ContratoVinculado(empresa.Id));

        var resultado = await Ejecutar(comando, empresa, puerto, CifNuevo);

        resultado.Error!.Codigo.Should().Be(codigo);
        puerto.Preguntados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Cliente)]
    [InlineData(Subcontrata)]
    public async Task Sin_el_puerto_registrado_cambiar_el_CIF_falla_cerrado(string comando)
    {
        var empresa = Editable(comando);

        var accion = () => Ejecutar(comando, empresa, puerto: null, CifNuevo);

        await accion.Should().ThrowAsync<InvalidOperationException>().WithMessage("*IUsoCifEmpresaContratista*");
        _unidad.VecesGuardado.Should().Be(0);
        empresa.Cif.Should().Be(CifActual);
    }

    [Theory]
    [InlineData(Cliente)]
    [InlineData(Subcontrata)]
    public async Task Sin_el_puerto_registrado_editar_sin_cambiar_el_CIF_sigue_abierto(string comando)
    {
        var empresa = Editable(comando);

        var resultado = await Ejecutar(comando, empresa, puerto: null, CifActual, razonSocial: "Renombrada S.L.");

        resultado.EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(Cliente)]
    [InlineData(Subcontrata)]
    public async Task Cambiar_el_CIF_comprueba_y_guarda_bajo_el_bloqueo_de_los_contratos(string comando)
    {
        var empresa = Editable(comando);
        var puerto = new UsoCifEmpresaContratistaEnMemoria();
        var guardadoBajoBloqueo = false;
        _unidad.AlGuardar = () => guardadoBajoBloqueo = puerto.DentroDelBloqueo;

        var resultado = await Ejecutar(comando, empresa, puerto, CifNuevo);

        resultado.EsExitoso.Should().BeTrue(resultado.Error?.Mensaje);
        puerto.Bloqueadas.Should().Equal([empresa.Id]);
        puerto.PreguntasSinBloqueo.Should().Be(0, "una comprobación sin bloqueo deja pasar un vínculo concurrente");
        guardadoBajoBloqueo.Should().BeTrue("el guardado va en la misma transacción que la comprobación");
    }

    /// <summary>Issue #2118: la Asignación de Cartera se revoca mientras el cambio de CIF espera el bloqueo.</summary>
    [Theory]
    [InlineData(Cliente, "Cliente.NoEncontrado")]
    [InlineData(Subcontrata, "Subcontrata.NoEncontrada")]
    public async Task Una_Asignacion_de_Cartera_revocada_mientras_se_espera_el_bloqueo_no_deja_cambiar_el_CIF(string comando, string codigo)
    {
        var empresa = Editable(comando);
        List<Guid> cartera = [empresa.Id];
        var puerto = new UsoCifEmpresaContratistaEnMemoria { AlBloquear = cartera.Clear };
        var alcance = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: cartera, subcontrataIdsVisibles: cartera, subcontrataIdsParaGestion: cartera);

        var resultado = await Ejecutar(comando, empresa, puerto, CifNuevo, alcance: alcance);

        resultado.Error!.Codigo.Should().Be(codigo);
        (puerto.Deshechas, _unidad.VecesGuardado).Should().Be((1, 0));
        empresa.Cif.Should().Be(CifActual);
    }

    private Empresa Editable(string comando)
    {
        var empresa = comando == Cliente
            ? Empresa.CrearComoCliente(RazonSocial, CifActual, false, null, null)
            : Empresa.CrearComoSubcontrata(RazonSocial, CifActual, NivelServicioSubcontrata.Gestionada.ToString());
        _repo.Agregar(empresa);
        return empresa;
    }

    private Task<Result> Ejecutar(
        string comando, Empresa empresa, IUsoCifEmpresaContratista? puerto, string cif, string razonSocial = RazonSocial,
        AlcanceDatosServiceFalso? alcance = null, Guid? version = null)
    {
        alcance ??= new AlcanceDatosServiceFalso();
        var versionVista = version ?? empresa.Version;
        return comando switch
        {
            Cliente => new EditarClienteCommandHandler(_repo, alcance, _unidad, puerto)
                .Handle(new EditarClienteCommand(empresa.Id, razonSocial, cif, false, null, versionVista), default),
            Subcontrata => new EditarSubcontrataCommandHandler(_repo, new RelacionesEmpresarialesFijas(),
                    new Documentos.EmpresasQueryContextFalso(), guardDeCierre: null!, alcance, _unidad,
                    new TenantActualFijo(Guid.NewGuid()), OutboundCerradoTenantTecFijo.Abierto(), puerto)
                .Handle(new EditarSubcontrataCommand(empresa.Id, razonSocial, cif, [], [], versionVista), default),
            _ => throw new ArgumentOutOfRangeException(nameof(comando)),
        };
    }

    /// <summary>Un contrato vinculado y con límite de otra Empresa contratista, con <paramref name="empresaId"/> de subcontratista.</summary>
    internal static ContratoAcceso ConSubcontratistaYLimite(Guid empresaId)
    {
        var contrato = ContratoVinculado(Guid.NewGuid());
        contrato.AnadirParticipacion(empresaId, Hoy.AddDays(-10), participacionPadreId: contrato.Participaciones.Single().Id);
        typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.CupoTrabajadores))!.SetValue(contrato, 5);
        return contrato;
    }

    /// <summary>Un contrato de acceso activo de <paramref name="empresaId"/> como Empresa contratista, ya vinculado.</summary>
    private static ContratoAcceso ContratoVinculado(Guid empresaId)
    {
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), empresaId, Hoy.AddDays(-30), null, null);
        contrato.VincularTenantContratista(Guid.NewGuid());
        return contrato;
    }
}
