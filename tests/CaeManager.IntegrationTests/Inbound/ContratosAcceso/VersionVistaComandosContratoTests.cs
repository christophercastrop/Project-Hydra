using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso;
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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class ContratosAccesoBajoRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_version_vista_permite_guardar_y_distingue_la_antigua_de_la_ausente(bool renovar)
    {
        await using var pantalla = Contexto(_propietario.Id, _administrador);
        var inicial = await LeerAsync(pantalla);
        inicial.Version.Should().NotBeEmpty();
        var fin = DiaDeNegocio.Hoy().AddDays(40);

        await using var otro = Contexto(_propietario.Id, _administrador);
        (await CambiarFinAsync(otro, renovar, fin, inicial.Version)).EsExitoso.Should().BeTrue();
        var confirmado = await LeerAsync(otro);
        confirmado.Version.Should().NotBeEmpty().And.NotBe(inicial.Version);
        confirmado.FechaFin.Should().Be(fin);

        // La pantalla no deja una entidad seguida. El manejador lee la versión nueva y EF aceptaría el segundo cambio.
        var antigua = await CambiarFinAsync(pantalla, renovar, fin.AddDays(1), inicial.Version);
        antigua.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        var ausente = await CambiarFinAsync(pantalla, renovar, fin.AddDays(1), Guid.Empty);
        ausente.Error.Codigo.Should().Be("ContratoAcceso.VersionRequerida");
        pantalla.ChangeTracker.HasChanges().Should().BeFalse();

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var final = await LeerAsync(lectura);
        final.Version.Should().Be(confirmado.Version);
        final.FechaFin.Should().Be(fin);
        var cambio = await lectura.HistorialVigenciaContratos.SingleAsync(h => h.ContratoAccesoId == _contratoVigente);
        cambio.Origen.Should().Be(renovar ? OrigenCambioVigencia.Renovacion : OrigenCambioVigencia.Edicion);
        cambio.FechaFinAnterior.Should().Be(inicial.FechaFin);
        cambio.FechaFinNueva.Should().Be(fin);

        Task<ContratoAcceso> LeerAsync(CaeManagerDbContext db) =>
            db.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contratoVigente);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Solo_la_version_vista_valida_llega_al_conflicto_de_EF_al_guardar(bool renovar)
    {
        var carrera = new CambiaNotasAlGuardar(() => Contexto(_propietario.Id, _administrador), _contratoVigente, _administrador);
        await using var escritura = Contexto(_propietario.Id, _administrador, carrera);
        var inicial = await escritura.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contratoVigente);
        var fin = DiaDeNegocio.Hoy().AddDays(40);

        var ausente = await CambiarFinAsync(escritura, renovar, fin, Guid.Empty);
        ausente.Error.Codigo.Should().Be("ContratoAcceso.VersionRequerida");

        var guardar = () => CambiarFinAsync(escritura, renovar, fin, inicial.Version);
        var error = (await guardar.Should().ThrowAsync<DbUpdateConcurrencyException>()).Which;
        error.Entries.Select(e => e.Entity).OfType<ContratoAcceso>().Should().Contain(c => c.Id == _contratoVigente);

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var final = await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        final.Notas.Should().Be("Cambio concurrente");
        final.Version.Should().NotBe(inicial.Version);
        final.FechaFin.Should().Be(inicial.FechaFin);
        (await lectura.HistorialVigenciaContratos.AnyAsync(h => h.ContratoAccesoId == _contratoVigente)).Should().BeFalse();
    }

    private Task<Result> CambiarFinAsync(CaeManagerDbContext db, bool renovar, DateOnly fin, Guid version)
    {
        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var alcance = new AlcanceDatosService(db, usuario, tenant, new SesionPrivilegiadaAusente());
        var autorizacion = new AutorizacionInbound(usuario);
        var repositorio = new ContratoAccesoRepository(db);
        return renovar
            ? new RenovarContratoAccesoCommandHandler(repositorio, alcance, db, usuario, TimeProvider.System, autorizacion)
                .Handle(new(_contratoVigente, fin, version), CancellationToken.None)
            : new ActualizarContratoAccesoCommandHandler(repositorio, alcance, db, usuario, TimeProvider.System, autorizacion)
                .Handle(new(_contratoVigente, fin, "Edición", version), CancellationToken.None);
    }

    private sealed class CambiaNotasAlGuardar(Func<CaeManagerDbContext> abrir, Guid contratoId, Guid usuarioId) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await using var otro = abrir();
            var contrato = await otro.ContratosAcceso.SingleAsync(c => c.Id == contratoId, cancellationToken);
            contrato.Actualizar(contrato.FechaFin, "Cambio concurrente", usuarioId, DateTime.UtcNow);
            await otro.SaveChangesAsync(cancellationToken);
            return result;
        }
    }
}
