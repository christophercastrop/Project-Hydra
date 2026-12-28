using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;
using CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Requisitos;

/// <summary>
/// Las altas de Actividad y de ajuste de requisito, cuando se pierde la respuesta de un COMMIT ya confirmado: responden con su
/// resultado original sin volver a ejecutarse, aunque entre medias se anule lo dado de alta.
/// </summary>
public partial class NoAplicaRequisitoCommandsBajoRuntimeTests
{
    [Fact]
    public async Task El_alta_de_una_Actividad_recupera_su_confirmacion_sin_repetirse()
    {
        var pintura = new ActividadCatalogo("confirmacion-pintura", "Pintura");
        await using (var siembra = Contexto(_tceX.Id))
        {
            siembra.CatalogoActividades.Add(pintura);
            await siembra.SaveChangesAsync();
        }

        var perdida = new PerdidaDeRespuestaDelCommit(async () =>
        {
            await using var otra = Contexto(_tceX.Id, _usuarioX);
            var alta = await otra.ActividadesContrato.AsNoTracking().SingleAsync(a => a.ContratoAccesoId == _contrato);
            var anulada = await new QuitarActividadContratoCommandHandler(new ContratoAccesoRepository(otra),
                new ActividadContratoRepository(otra), new AlcanceDatosServiceFalso(), Usuario(), otra,
                Reloj, new AutorizacionQuePermite(), new TenantActualAmbiental { TenantId = _tceX.Id },
                new InvalidadorAlcanceInerte(), otra, new TransaccionDeComando(otra))
                .Handle(new QuitarActividadContratoCommand(alta.Id, null, "Anotada por error", alta.Version), CancellationToken.None);
            anulada.EsExitoso.Should().BeTrue(anulada.Error.Mensaje);
        });
        await using var contexto = Contexto(_tceX.Id, _usuarioX, perdida);

        var resultado = await new AnadirActividadContratoCommandHandler(new ContratoAccesoRepository(contexto),
            new ActividadContratoRepository(contexto), contexto, new AlcanceDatosServiceFalso(), Usuario(),
            new TransaccionDeComando(contexto), contexto, Reloj, new AutorizacionQuePermite(),
            new TenantActualAmbiental { TenantId = _tceX.Id }, new InvalidadorAlcanceInerte(), contexto)
            .Handle(new AnadirActividadContratoCommand(_contrato, pintura.Id, Hoy.AddDays(2)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        perdida.IntercaladaTerminada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1);
        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        var unica = await lectura.ActividadesContrato.SingleAsync(a => a.ContratoAccesoId == _contrato);
        unica.Id.Should().Be(resultado.Valor);
        unica.EstaAnulada.Should().BeTrue("la anulación posterior se conserva");
    }

    [Fact]
    public async Task El_alta_de_un_ajuste_recupera_su_confirmacion_sin_repetirse()
    {
        var perdida = new PerdidaDeRespuestaDelCommit(async () =>
        {
            await using var otra = Contexto(_tceX.Id, _usuarioX);
            var alta = await otra.AjustesRequisitoContrato.AsNoTracking().SingleAsync(a => a.ContratoAccesoId == _contrato);
            var anulado = await new AnularAjusteRequisitoContratoCommandHandler(new AjusteRequisitoContratoRepository(otra),
                new ContratoAccesoRepository(otra), new AlcanceDatosServiceFalso(), Usuario(), new TransaccionDeComando(otra),
                otra, Reloj, new AutorizacionQuePermite())
                .Handle(new AnularAjusteRequisitoContratoCommand(alta.Id, "Anotado por error", alta.Version), CancellationToken.None);
            anulado.EsExitoso.Should().BeTrue(anulado.Error.Mensaje);
        });
        await using var contexto = Contexto(_tceX.Id, _usuarioX, perdida);

        var resultado = await CrearAjusteAsync(contexto, Hoy.AddDays(2));

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        perdida.IntercaladaTerminada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1);
        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        var unico = await lectura.AjustesRequisitoContrato.SingleAsync(a => a.ContratoAccesoId == _contrato);
        unico.Id.Should().Be(resultado.Valor);
        unico.AnuladoEnUtc.Should().NotBeNull("la anulación posterior se conserva");
    }
}
