using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.FormulariosCentro;

public partial class PublicacionFormularioCentroBajoRuntimeTests
{
    [Fact]
    public async Task La_matriz_del_Centro_distingue_simular_guardar_y_corregir_sin_pisar_otra_revision()
    {
        var corte = new ActividadCatalogo("corte-prueba", "Corte");
        var pintura = new ActividadCatalogo("pintura-prueba", "Pintura");
        await using (var semilla = Contexto(_tce.Id))
        {
            semilla.CatalogoActividades.AddRange(corte, pintura);
            await semilla.SaveChangesAsync();
        }

        await using var db = Contexto(_tce.Id, _usuario);
        var centro = _requisitos.CentroId!.Value;
        var matrices = new MatricesConcurrenciaCentro(db);
        var usuario = new CurrentUserServiceFalso(_usuario, Roles.Administrador, tenantOrigenId: _tce.Id);
        var tenant = new TenantActualAmbiental { TenantId = _tce.Id };
        var puerta = new AutorizacionInboundQuePermite();
        var invalidar = new InvalidadorAlcanceInerte();
        ConfigurarMatrizConcurrenciaCentroCommandHandler Editor(bool linea = true, IAlcanceDatosService? cartera = null) =>
            new(puerta, matrices, cartera ?? new AlcanceDatosServiceFalso(), invalidar, tenant, usuario,
                new Linea(linea), new TransaccionDeComando(db), TimeProvider.System);
        var lector = new ObtenerConcurrenciaCentroQueryHandler(db, db, new AlcanceDatosServiceFalso(),
            puerta, new Linea(true), invalidar, tenant, usuario, new RelojDePrueba.RelojFijo(DateTimeOffset.UtcNow), matrices);

        var inicial = new ConfigurarMatrizConcurrenciaCentroCommand(centro, null,
            [new(corte.Id, pintura.Id), new(pintura.Id, corte.Id)]);
        (await Editor(false).Handle(inicial, default)).EsExitoso.Should().BeFalse();
        (await Editor(cartera: new AlcanceDatosServiceFalso(clienteIds: [])).Handle(inicial, default)).EsExitoso.Should().BeFalse();
        (await Editor(cartera: new AlcanceDatosServiceFalso(centroIds: [])).Handle(inicial, default)).EsExitoso.Should().BeFalse();
        var visibles = new List<Guid> { centro };
        var revocar = new ConfigurarMatrizConcurrenciaCentroCommandHandler(puerta, matrices,
            new AlcanceDatosServiceFalso(centroIds: visibles), new RevocarAlReleer(visibles), tenant, usuario,
            new Linea(true), new TransaccionDeComando(db), TimeProvider.System);
        (await revocar.Handle(inicial, default)).EsExitoso.Should().BeFalse();
        visibles.Add(centro);
        var alGuardar = new ConfigurarMatrizConcurrenciaCentroCommandHandler(puerta, matrices,
            new AlcanceDatosServiceFalso(centroIds: visibles), new RevocarAlReleer(visibles, 3), tenant, usuario,
            new Linea(true), new TransaccionDeComando(db), TimeProvider.System);
        (await alGuardar.Handle(inicial, default)).EsExitoso.Should().BeFalse();
        (await matrices.ActualAsync(centro, default)).Should().BeNull();
        var primera = (await Editor().Handle(inicial, default)).Valor;
        var guardada = (await lector.Handle(new(centro), default))!;
        guardada.EsSimulacion.Should().BeFalse();
        guardada.RevisionGuardadaId.Should().Be(primera);
        guardada.NumeroRevision.Should().Be(1);
        guardada.ParesGuardados.Should().ContainSingle();
        await using (var cambio = Contexto(_tce.Id))
        {
            var retirada = await cambio.CatalogoActividades.SingleAsync(a => a.Id == corte.Id);
            retirada.Retirar();
            await cambio.SaveChangesAsync();
        }
        (await lector.Handle(new(centro, [new(pintura.Id, corte.Id)]), default))!.EsSimulacion.Should().BeTrue();
        (await lector.Handle(new(centro, [new(corte.Id, corte.Id)]), default)).Should().BeNull();
        (await lector.Handle(new(centro, [new(corte.Id, Guid.NewGuid())]), default)).Should().BeNull();
        (await lector.Handle(new(centro, []), default))!.EsSimulacion.Should().BeTrue();
        (await Editor().Handle(inicial, default)).Error.Should().Be(ConfigurarMatrizConcurrenciaCentroCommandHandler.Cambio);
        var segunda = inicial with { RevisionEsperadaId = primera };
        (await Editor().Handle(segunda, default)).Error.Should().Be(ConfigurarMatrizConcurrenciaCentroCommandHandler.SinCambios);
        (await Editor().Handle(segunda with { Pares = [new(corte.Id, Guid.NewGuid())] }, default)).Error
            .Should().Be(ConfigurarMatrizConcurrenciaCentroCommandHandler.Cambio);
        var vacia = (await Editor().Handle(segunda with { Pares = [] }, default)).Valor;
        (await Editor().Handle(segunda, default)).Error.Should().Be(ConfigurarMatrizConcurrenciaCentroCommandHandler.Cambio);
        var actual = (await matrices.ActualAsync(centro, default))!;
        actual.Id.Should().Be(vacia);
        actual.AnteriorId.Should().Be(primera);
        actual.Pares().Should().BeEmpty();
        actual.Revision.Should().Be(2);
        (await db.RegistrosAuditoria.CountAsync(r => r.EntidadId == primera || r.EntidadId == vacia)).Should().Be(2);
        var noAdmitida = MatrizConcurrenciaCentro.Configurar(centro, actual, [new(corte.Id, pintura.Id)], _usuario, DateTime.UtcNow);
        (await matrices.GuardarAsync(noAdmitida, default)).Should().BeFalse();
        await using var otro = Contexto(_otro.Id, _ajeno);
        (await new MatricesConcurrenciaCentro(otro).ActualAsync(centro, default)).Should().BeNull();
    }
}
