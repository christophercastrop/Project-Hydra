using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.TiposDocumento.Commands.ActualizarPerfilDocumentoOficialGlobal;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;

namespace CaeManager.Application.Tests.TiposDocumento;

public class ActualizarPerfilDocumentoOficialGlobalCommandHandlerTests
{
    private readonly TipoDocumentoRepositorioFalso _repositorio = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();

    private CaeManager.Domain.Documentos.TipoDocumento Tipo(AmbitoAplicacion ambito, PerfilDocumentoOficial perfil = PerfilDocumentoOficial.Ninguno)
    {
        var tipo = new CaeManager.Domain.Documentos.TipoDocumento("Certificado", 1, true, 1, ambito);
        if (perfil != PerfilDocumentoOficial.Ninguno)
            tipo.EstablecerPerfilDocumentoOficial(perfil);
        _repositorio.Agregar(tipo);
        return tipo;
    }

    private Task<Result> Establecer(Guid tipoId, PerfilDocumentoOficial perfil, string? rol = "Administrador") =>
        new ActualizarPerfilDocumentoOficialGlobalCommandHandler(_repositorio, _unitOfWork, new CurrentUserServiceFalso(Guid.NewGuid(), rol))
            .Handle(new ActualizarPerfilDocumentoOficialGlobalCommand(tipoId, perfil), CancellationToken.None);

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    [InlineData(null)]
    public async Task Otros_roles_no_pueden_poner_ni_quitar_el_perfil_oficial(string? rol)
    {
        var sinPerfil = Tipo(AmbitoAplicacion.Empresa);
        var conPerfil = Tipo(AmbitoAplicacion.Empresa, PerfilDocumentoOficial.CorrienteTgss);

        (await Establecer(sinPerfil.Id, PerfilDocumentoOficial.CorrienteAeat, rol)).Error.Codigo.Should().Be("PerfilDocumentoOficial.SoloAdministrador");
        (await Establecer(conPerfil.Id, PerfilDocumentoOficial.Ninguno, rol)).Error.Codigo.Should().Be("PerfilDocumentoOficial.SoloAdministrador");

        sinPerfil.PerfilDocumentoOficial.Should().Be(PerfilDocumentoOficial.Ninguno);
        conPerfil.PerfilDocumentoOficial.Should().Be(PerfilDocumentoOficial.CorrienteTgss);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Empresa)]
    [InlineData(AmbitoAplicacion.Cliente)]
    public async Task Un_Administrador_lo_cambia_en_un_tipo_de_Empresa_o_de_Cliente(AmbitoAplicacion ambito)
    {
        var tipo = Tipo(ambito);

        (await Establecer(tipo.Id, PerfilDocumentoOficial.CorrienteTgss)).EsExitoso.Should().BeTrue();

        tipo.PerfilDocumentoOficial.Should().Be(PerfilDocumentoOficial.CorrienteTgss);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task En_un_tipo_de_Trabajador_o_en_uno_que_no_existe_no_se_guarda()
    {
        var tipo = Tipo(AmbitoAplicacion.Trabajador);

        (await Establecer(tipo.Id, PerfilDocumentoOficial.CorrienteTgss)).Error.Codigo.Should().Be("PerfilDocumentoOficial.AmbitoIncorrecto");
        (await Establecer(Guid.NewGuid(), PerfilDocumentoOficial.CorrienteTgss)).Error.Codigo.Should().Be("TipoDocumento.NoEncontrado");

        tipo.PerfilDocumentoOficial.Should().Be(PerfilDocumentoOficial.Ninguno);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }
}
