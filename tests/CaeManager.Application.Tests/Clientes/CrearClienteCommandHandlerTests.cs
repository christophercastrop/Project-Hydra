using CaeManager.Application.Clientes;
using CaeManager.Application.Clientes.Commands.CrearCliente;
using CaeManager.Application.Tests.Operaciones;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Clientes;

public class CrearClienteCommandHandlerTests
{
    [Fact]
    public void El_nombre_de_la_Organizacion_SPA_tiene_el_limite_de_la_ficha()
    {
        var nombre = new string('A', Empresa.LongitudMaximaCampoFicha);
        var alta = new CrearClienteCommand("Montajes S.L.", CifValido, false, null, "43.21", nombre);
        var validador = new CrearClienteCommandValidator();

        validador.Validate(alta).IsValid.Should().BeTrue();
        validador.Validate(alta with { OrganizacionSpa = nombre + "X" }).Errors.Should()
            .Contain(e => e.PropertyName == nameof(CrearClienteCommand.OrganizacionSpa));
    }

    private const string CifValido = "B12345674";
    private const string OtroCifValido = "P1234567D";

    [Theory]
    [InlineData(null, "No tiene SPA", "Cnae")]
    [InlineData("  ", "Prevención Norte", "Cnae")]
    [InlineData("99.999", "No tiene SPA", "Cnae")]
    [InlineData("43.21", null, "OrganizacionSpa")]
    [InlineData("43.21", "  ", "OrganizacionSpa")]
    public async Task Rechaza_datos_de_alta_incompletos_antes_de_agregar(string? cnae, string? prevencion, string campo)
    {
        var repositorio = new EmpresaRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new CrearClienteCommandHandler(repositorio, unitOfWork, new CurrentUserServiceFalso(), new TransaccionDeComandoFalsa(), new BloqueoCarteraUsuarioFalso(),
            new DirectorioDestinosCarteraFalso(new DestinoCartera(true, "GestorCae", null, false)));

        var comando = new CrearClienteCommand("Montajes S.L.", CifValido, false, null, cnae, prevencion);
        new CrearClienteCommandValidator().Validate(comando).Errors.Should().Contain(e => e.PropertyName == campo);

        var resultado = await handler.Handle(comando, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Empresa.DatosAlta");
        repositorio.Empresas.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crea_el_cliente_y_guarda_cuando_la_razon_social_no_esta_repetida()
    {
        var repositorio = new EmpresaRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new CrearClienteCommandHandler(repositorio, unitOfWork, new CurrentUserServiceFalso(), new TransaccionDeComandoFalsa(), new BloqueoCarteraUsuarioFalso(),
            new DirectorioDestinosCarteraFalso(new DestinoCartera(true, "GestorCae", null, false)));

        var resultado = await handler.Handle(
            new CrearClienteCommand("Cadena Industrial Iberia S.A.", CifValido, true, "Notas", "43.21", "Prevención Norte"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        repositorio.Empresas.Should().ContainSingle(c => c.RazonSocial == "Cadena Industrial Iberia S.A.");
        repositorio.Empresas.Single().Cnae.Should().Be("43.21");
        repositorio.Empresas.Single().OrganizacionSpa.Should().Be("Prevención Norte");
        unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Falla_cuando_ya_existe_un_cliente_con_la_misma_razon_social()
    {
        var repositorio = new EmpresaRepositorioFalso();
        repositorio.Agregar(Empresa.CrearComoCliente("RENDELSUR", CifValido, false, null, null));
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new CrearClienteCommandHandler(repositorio, unitOfWork, new CurrentUserServiceFalso(), new TransaccionDeComandoFalsa(), new BloqueoCarteraUsuarioFalso(),
            new DirectorioDestinosCarteraFalso(new DestinoCartera(true, "GestorCae", null, false)));

        var resultado = await handler.Handle(new CrearClienteCommand("RENDELSUR", OtroCifValido, false, null, "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Cliente.RazonSocialDuplicada");
        resultado.Error.Mensaje.Should().Be("Ya existe una empresa con esta razón social.");
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Falla_cuando_ya_existe_un_cliente_con_el_mismo_cif()
    {
        var repositorio = new EmpresaRepositorioFalso();
        repositorio.Agregar(Empresa.CrearComoCliente("RENDELSUR", CifValido, false, null, null));
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new CrearClienteCommandHandler(repositorio, unitOfWork, new CurrentUserServiceFalso(), new TransaccionDeComandoFalsa(), new BloqueoCarteraUsuarioFalso(),
            new DirectorioDestinosCarteraFalso(new DestinoCartera(true, "GestorCae", null, false)));

        var resultado = await handler.Handle(new CrearClienteCommand("Otra razón social", CifValido, false, null, "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Cliente.CifDuplicado");
        resultado.Error.Mensaje.Should().Be("Ya existe una empresa con este CIF.");
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Asigna_automaticamente_al_gestor_cae_que_lo_crea()
    {
        var repositorio = new EmpresaRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var gestorId = Guid.NewGuid();
        var handler = new CrearClienteCommandHandler(repositorio, unitOfWork, new CurrentUserServiceFalso(gestorId, "GestorCae"), new TransaccionDeComandoFalsa(), new BloqueoCarteraUsuarioFalso(),
            new DirectorioDestinosCarteraFalso(new DestinoCartera(true, "GestorCae", null, false)));

        var resultado = await handler.Handle(new CrearClienteCommand("RENDELSUR", CifValido, false, null, "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        repositorio.Empresas.Single().EjecutivoUsuarioId.Should().Be(gestorId);
    }

    [Fact]
    public async Task No_asigna_gestor_cuando_lo_crea_otro_rol()
    {
        var repositorio = new EmpresaRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var administradorId = Guid.NewGuid();
        var handler = new CrearClienteCommandHandler(repositorio, unitOfWork, new CurrentUserServiceFalso(administradorId, "Administrador"), new TransaccionDeComandoFalsa(), new BloqueoCarteraUsuarioFalso(),
            new DirectorioDestinosCarteraFalso(new DestinoCartera(true, "GestorCae", null, false)));

        var resultado = await handler.Handle(new CrearClienteCommand("RENDELSUR", CifValido, false, null, "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        repositorio.Empresas.Single().EjecutivoUsuarioId.Should().BeNull();
    }

    /// <summary>
    /// Revisión Codex de FS-25 (ronda 2): el alta toma el candado compartido de cartera del
    /// Gestor CAE que la crea y, si su cuenta quedó desactivada mientras esperaba, no se crea
    /// el Cliente empresarial con él como Gestor CAE de referencia.
    /// </summary>
    [Fact]
    public async Task Un_Gestor_CAE_desactivado_mientras_esperaba_el_candado_no_se_queda_el_cliente()
    {
        var repositorio = new EmpresaRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var gestorId = Guid.NewGuid();
        var bloqueo = new BloqueoCarteraUsuarioFalso();
        var handler = new CrearClienteCommandHandler(repositorio, unitOfWork, new CurrentUserServiceFalso(gestorId, "GestorCae"),
            new TransaccionDeComandoFalsa(), bloqueo,
            new DirectorioDestinosCarteraFalso(new DestinoCartera(false, "GestorCae", null, false)));

        var resultado = await handler.Handle(new CrearClienteCommand("RENDELSUR", CifValido, false, null, "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Cliente.DestinoInactivo");
        bloqueo.Compartidos.Should().Equal(gestorId);
        unitOfWork.VecesGuardado.Should().Be(0);
    }
}

