using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.FijarCondicionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class ContratosAccesoBajoRuntimeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renovar_y_fijar_condiciones_con_la_misma_version_no_pisan_cambios(bool renovarPrimero)
    {
        await using var primero = Contexto(_propietario.Id, _administrador);
        await using var segundo = Contexto(_propietario.Id, _administrador);
        // Las lecturas de pantalla no deben dejar la versión antigua en el rastreador del segundo comando.
        var inicial = await LeerAsync(primero);
        var otraLectura = await LeerAsync(segundo);
        inicial.Version.Should().NotBeEmpty().And.Be(otraLectura.Version);
        var nuevoFin = DiaDeNegocio.Hoy().AddDays(40);

        (await EditarAsync(primero, renovarPrimero, inicial.Version)).EsExitoso.Should().BeTrue();
        var confirmado = await LeerAsync(primero);
        confirmado.Version.Should().NotBe(inicial.Version);
        var obsoleto = await EditarAsync(segundo, !renovarPrimero, otraLectura.Version);
        obsoleto.EsExitoso.Should().BeFalse();
        obsoleto.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var final = await LeerAsync(lectura);
        final.Version.Should().Be(confirmado.Version);
        final.FechaFin.Should().Be(renovarPrimero ? nuevoFin : inicial.FechaFin);
        final.Tipo.Should().Be(renovarPrimero ? inicial.Tipo : TipoContratoAcceso.Obra);
        var historial = await lectura.HistorialVigenciaContratos.Where(h => h.ContratoAccesoId == _contratoVigente).ToListAsync();
        if (renovarPrimero)
        {
            var cambio = historial.Should().ContainSingle().Which;
            cambio.Origen.Should().Be(OrigenCambioVigencia.Renovacion);
            cambio.FechaFinAnterior.Should().Be(inicial.FechaFin);
            cambio.FechaFinNueva.Should().Be(nuevoFin);
        }
        else
            historial.Should().BeEmpty();

        Task<ContratoAcceso> LeerAsync(CaeManagerDbContext db) =>
            db.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contratoVigente);

        Task<Result> EditarAsync(CaeManagerDbContext db, bool renovar, Guid version)
        {
            var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
            var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
            var alcance = new AlcanceDatosService(db, usuario, tenant, new SesionPrivilegiadaAusente());
            var autorizacion = new AutorizacionInbound(usuario);
            var repositorio = new ContratoAccesoRepository(db);
            return renovar
                ? new RenovarContratoAccesoCommandHandler(repositorio, alcance, db, usuario, TimeProvider.System, autorizacion)
                    .Handle(new(_contratoVigente, nuevoFin, version), CancellationToken.None)
                : new FijarCondicionesContratoAccesoCommandHandler(repositorio, alcance, db, autorizacion)
                    .Handle(new(_contratoVigente, new(Tipo: TipoContratoAcceso.Obra), version), CancellationToken.None);
        }
    }
}
