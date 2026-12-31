using CaeManager.Application.CapacidadesTenant.Commands.RevocarCapacidadTenant;
using CaeManager.Application.Configuracion.Commands.FijarPlazoRetencionDocumentos;
using CaeManager.Application.Cumplimiento.Subencargados;
using CaeManager.Application.Plataforma.Commands.ConcederAdministradorPorPlataforma;
using CaeManager.Application.Plataforma.Commands.RevocarOperadorCaeExternoPorSoporte;
using CaeManager.Application.TiposDocumento.Commands.FijarPlazoRetencionTipoDocumento;
using CaeManager.Domain.Tenants;
using FluentValidation.TestHelper;

namespace CaeManager.Application.Tests.Common;

public class ValidacionDatosConfirmadosTests
{
    [Fact]
    public void La_concesion_de_Administrador_exige_el_rol_visto_y_la_Sesion_Privilegiada_revisada()
    {
        var comando = new ConcederAdministradorPorPlataformaCommand(
            Guid.NewGuid(), "Petición 123", "GestorCae", Guid.NewGuid(), Guid.NewGuid());
        var validador = new ConcederAdministradorPorPlataformaCommandValidator();

        validador.TestValidate(comando with { RolVisto = " " })
            .ShouldHaveValidationErrorFor(c => c.RolVisto).Only();
        validador.TestValidate(comando with { SesionRevisadaId = Guid.Empty })
            .ShouldHaveValidationErrorFor(c => c.SesionRevisadaId).Only();
    }

    [Fact]
    public void La_revocacion_del_Operador_CAE_externo_exige_un_recuento_no_negativo_y_la_sesion_revisada()
    {
        var comando = new RevocarOperadorCaeExternoPorSoporteCommand(Guid.NewGuid(), "Petición 123", 0, Guid.NewGuid());
        var validador = new RevocarOperadorCaeExternoPorSoporteCommandValidator();

        validador.TestValidate(comando with { RevocacionesVistas = -1 })
            .ShouldHaveValidationErrorFor(c => c.RevocacionesVistas).Only();
        validador.TestValidate(comando with { SesionRevisadaId = Guid.Empty })
            .ShouldHaveValidationErrorFor(c => c.SesionRevisadaId).Only();
    }

    [Fact]
    public void No_se_revoca_una_capacidad_sin_identificar_la_concesion_vista()
    {
        new RevocarCapacidadTenantCommandValidator()
            .TestValidate(new RevocarCapacidadTenantCommand(Guid.NewGuid(), CapacidadTenant.DerechosDelInteresado, Guid.Empty))
            .ShouldHaveValidationErrorFor(c => c.ConcesionVistaId).Only();
    }

    [Fact]
    public void La_objecion_exige_el_Tenant_propietario_visto_y_la_retirada_exige_la_version_vista()
    {
        new ObjetarSubencargadoCommandValidator()
            .TestValidate(new ObjetarSubencargadoCommand(Guid.NewGuid(), "Ubicación", Guid.Empty))
            .ShouldHaveValidationErrorFor(c => c.TenantPropietarioVistoId).Only();
        new RetirarSubencargadoCommandValidator()
            .TestValidate(new RetirarSubencargadoCommand(Guid.NewGuid(), "Sustitución", Guid.Empty))
            .ShouldHaveValidationErrorFor(c => c.VersionVista).Only();
    }

    [Fact]
    public void Ambos_plazos_de_conservacion_exigen_el_Tenant_propietario_visto()
    {
        new FijarPlazoRetencionDocumentosCommandValidator()
            .TestValidate(new FijarPlazoRetencionDocumentosCommand(1, 5, Guid.Empty))
            .ShouldHaveValidationErrorFor(c => c.TenantPropietarioVistoId).Only();
        new FijarPlazoRetencionTipoDocumentoCommandValidator()
            .TestValidate(new FijarPlazoRetencionTipoDocumentoCommand(Guid.NewGuid(), 1, null, 5, Guid.Empty))
            .ShouldHaveValidationErrorFor(c => c.TenantPropietarioVistoId).Only();
    }
}
