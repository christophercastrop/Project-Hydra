using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Identity;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    [Fact]
    public async Task Retirar_una_Participacion_cuenta_solo_a_los_afectados_y_distingue_si_ya_entraron()
    {
        var (_, portero, credencial) = await PrepararEntradaAutorizadaAsync();
        await using var gestion = Contexto(_lector.Id, _usuarioLector);
        var contrato = await gestion.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato.Id);
        var inicial = contrato.Participaciones.Single().Id;
        var otra = Empresa.CrearComoContraparte("Segunda Empresa contratista", "B10380228");
        gestion.Empresas.Add(otra);
        var segunda = contrato.AnadirParticipacion(otra.Id, _hoy.AddDays(-6));
        await gestion.SaveChangesAsync();

        IContratosAccesoQueryContext lectura = gestion;
        (await lectura.ContarEfectoRetiradaAsync(_contrato, inicial, default)).Should().BeNull("la ficha original ya cambió");
        (await lectura.ContarEfectoRetiradaAsync(contrato, inicial, default)).Should().Be(new EfectoRetiradaParticipacionDto(1, 0));
        await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        (await EntrarAsync(porteria, portero, credencial)).EsExitoso.Should().BeTrue();
        (await lectura.ContarEfectoRetiradaAsync(contrato, inicial, default)).Should().Be(new EfectoRetiradaParticipacionDto(1, 1));
        (await lectura.ContarEfectoRetiradaAsync(contrato, segunda.Id, default)).Should().Be(new EfectoRetiradaParticipacionDto(0, 0));

        var entrada = await porteria.RegistrosAcceso.AsNoTracking().SingleAsync();
        var salida = entrada.OcurridoEnUtc.AddSeconds(1);
        porteria.RegistrosAcceso.Add(RegistroAcceso.RegistrarSalida(entrada, MedioRegistroAcceso.PorteriaWeb,
            new RegistroAcceso.Sujeto(entrada.CredencialId, _contratista.Id, _ana, entrada.SujetoNombre),
            VeredictoRegistroAcceso.Autorizado, salida, salida, portero, null, Guid.NewGuid()));
        await porteria.SaveChangesAsync();
        (await lectura.ContarEfectoRetiradaAsync(contrato, inicial, default)).Should().Be(new EfectoRetiradaParticipacionDto(1, 0));

        await using var ajeno = Contexto(_contratista.Id, _usuarioContratista);
        (await ((IContratosAccesoQueryContext)ajeno).ContarEfectoRetiradaAsync(contrato, inicial, default)).Should().BeNull();
    }
}
