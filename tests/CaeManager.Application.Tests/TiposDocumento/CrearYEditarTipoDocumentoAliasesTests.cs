using CaeManager.Application.TiposDocumento.Commands.CrearTipoDocumento;
using CaeManager.Application.TiposDocumento.Commands.EditarTipoDocumento;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.TiposDocumento;

/// <summary>
/// Cubre la precondición de la limpieza de nombres del catálogo (taxonomía
/// documental CAE §2bis): el campo de alias, sin el cual la única forma de
/// encontrar "TC2" era que estuviera escrito dentro del nombre.
/// </summary>
public class CrearYEditarTipoDocumentoAliasesTests
{
    private static CrearTipoDocumentoCommand ComandoCrear(IReadOnlyList<string>? aliases) =>
        new("Relación Nominal de Trabajadores", null, false, 1, AmbitoAplicacion.Empresa,
            RequisitoDocumental.No, NaturalezaJuridica.RequisitoCliente,
            null, null, null, null, null, [], aliases);

    [Fact]
    public async Task Sin_activacion_no_se_puede_forzar_la_declaracion_desde_el_comando()
    {
        DeclaracionOrdinariaDeAlta.Disponible.Should().BeFalse();
        var repositorio = new TipoDocumentoRepositorioFalso();
        var handler = new CrearTipoDocumentoCommandHandler(
            repositorio, new TipoDocumentoCentroRepositorioFalso(), new CentrosQueryContextFalso(), new AlcanceDatosServiceFalso(),
            new UnitOfWorkFalso(), new CurrentUserServiceFalso(rol: "Administrador"), new CaeManager.Application.Common.InvalidadorAlcanceInerte(),
            new ActorAuditoriaFijoFalso(CaeManager.Application.Common.ActorAuditoria.Normal(Guid.NewGuid())));
        var alta = ComandoCrear(["RNT"]);
        (await handler.Handle(alta with { DeclaroOrdinario = true }, default)).EsExitoso.Should().BeFalse();
        repositorio.Tipos.Should().BeEmpty();

        (await handler.Handle(alta, default)).EsExitoso.Should().BeTrue();
        repositorio.Tipos.Single().RevelaSalud.Should().BeTrue();
    }

    [Fact]
    public async Task Crear_guarda_los_alias_indicados()
    {
        var repositorio = new TipoDocumentoRepositorioFalso();
        var handler = new CrearTipoDocumentoCommandHandler(
            repositorio, new TipoDocumentoCentroRepositorioFalso(), new CentrosQueryContextFalso(), new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), new CurrentUserServiceFalso(rol: "Administrador"), new CaeManager.Application.Common.InvalidadorAlcanceInerte());

        var resultado = await handler.Handle(ComandoCrear(["TC2", "RNT"]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var creado = repositorio.Tipos.Single();
        creado.Aliases.Select(a => a.Texto).Should().BeEquivalentTo(["TC2", "RNT"]);
    }

    [Fact]
    public async Task Crear_sin_alias_no_falla()
    {
        var repositorio = new TipoDocumentoRepositorioFalso();
        var handler = new CrearTipoDocumentoCommandHandler(
            repositorio, new TipoDocumentoCentroRepositorioFalso(), new CentrosQueryContextFalso(), new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), new CurrentUserServiceFalso(rol: "Administrador"), new CaeManager.Application.Common.InvalidadorAlcanceInerte());

        var resultado = await handler.Handle(ComandoCrear(null), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        repositorio.Tipos.Single().Aliases.Should().BeEmpty();
    }

    [Fact]
    public async Task Editar_reemplaza_el_conjunto_de_alias()
    {
        var repositorio = new TipoDocumentoRepositorioFalso();
        var tipo = new TipoDocumento("Relación Nominal de Trabajadores", null, false, 1, AmbitoAplicacion.Empresa);
        tipo.EstablecerAliases(["TC2"]);
        repositorio.Agregar(tipo);
        var handler = new EditarTipoDocumentoCommandHandler(
            repositorio, new TipoDocumentoCentroRepositorioFalso(), new CentrosQueryContextFalso(), new AltaAcreditacionesPlataformaServiceFalso(), new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), new CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa(), new CurrentUserServiceFalso(rol: "Administrador"));

        var resultado = await handler.Handle(
            new EditarTipoDocumentoCommand(
                tipo.Id, tipo.Nombre, null, false, 1,
                RequisitoDocumental.No, NaturalezaJuridica.RequisitoCliente,
                null, null, null, null, null, [], ["RNT"]),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        tipo.Aliases.Select(a => a.Texto).Should().BeEquivalentTo(["RNT"]);
    }
}
