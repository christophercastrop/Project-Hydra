using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class ContratosAccesoBajoRuntimeTests
{
    [Fact]
    public async Task El_contrato_ajeno_y_el_inexistente_devuelven_nulo()
    {
        await GuardarNotaAsync(_propietario.Id, _administrador, _contratoVigente, "Nota propia");
        await GuardarNotaAsync(_ajeno.Id, _administradorAjeno, _contratoAjeno, "Nota ajena");

        await using var contexto = Contexto(_propietario.Id, _administrador);
        var consulta = Consulta(contexto, _propietario.Id, _administrador);
        var propio = await consulta.Handle(new(_contratoVigente), CancellationToken.None);
        propio.Should().NotBeNull();
        propio!.Id.Should().Be(_contratoVigente);
        propio.Notas.Should().Be("Nota propia");
        propio.Participaciones.Select(p => p.EmpresaContratistaId).Should().Equal([_contratista]);

        (await consulta.Handle(new(_contratoAjeno), CancellationToken.None)).Should().BeNull();
        (await consulta.Handle(new(Guid.NewGuid()), CancellationToken.None)).Should().BeNull();

        await using var otro = Contexto(_ajeno.Id, _administradorAjeno);
        var ajeno = await Consulta(otro, _ajeno.Id, _administradorAjeno)
            .Handle(new(_contratoAjeno), CancellationToken.None);
        ajeno.Should().NotBeNull();
        ajeno!.Notas.Should().Be("Nota ajena");
        ajeno.Participaciones.Select(p => p.EmpresaContratistaId).Should().Equal([_contratistaAjena]);

        async Task GuardarNotaAsync(Guid tenantId, Guid usuarioId, Guid id, string nota)
        {
            await using var escritura = Contexto(tenantId, usuarioId);
            var contrato = await escritura.ContratosAcceso.SingleAsync(c => c.Id == id);
            contrato.Actualizar(contrato.FechaFin, CambioNotasContrato.Fijar(nota), usuarioId, DateTime.UtcNow);
            await escritura.SaveChangesAsync();
        }

        static ObtenerContratoAccesoPorIdQueryHandler Consulta(CaeManagerDbContext db, Guid tenantId, Guid usuarioId)
        {
            var usuario = new CurrentUserServiceFalso(usuarioId, Roles.Administrador, tenantId, papel: PapelActivo.TenantDeOrigen);
            var tenant = new TenantActualAmbiental { TenantId = tenantId };
            var sesion = new SesionPrivilegiadaAusente();
            return new(db, new AlcanceDatosService(db, usuario, tenant, sesion),
                new PoliticaNotaInterna(usuario, sesion, tenant), new AutorizacionInbound(usuario));
        }
    }
}
