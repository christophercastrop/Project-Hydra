using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class RevisionIdentidadContratoTests : BunitContext
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Solo_se_revalida_con_el_numero_mostrado_del_original_autorizado(bool mismoTrabajador)
    {
        Services.AddLocalization();
        this.ConRolDeEscritura();
        var contrato = Guid.NewGuid();
        var trabajador = Guid.NewGuid();
        var emision = new DateOnly(2026, 3, 1);
        var copia = new EvidenciaInboundDto(Guid.NewGuid(), contrato, Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), "Formación", trabajador, "Ana Pérez", "12345678Z", emision, null,
            false, null, true, null, EstadoEvidenciaInbound.Aceptada, null, null, Guid.NewGuid(), DateTime.UtcNow, Guid.NewGuid())
        { PendientePorIdentidad = true };
        var original = new DocumentoInboundDto(copia.DocumentoOrigenId, mismoTrabajador ? trabajador : Guid.NewGuid(),
            "Ana", "Pérez", "X1234567L", "Formación", emision, null, EstadoVigenciaDocumento.VenceEnFecha,
            false, false, DateTime.UtcNow);
        var mediador = new MediadorPorFuncion(p => p switch
        {
            ObtenerEvidenciasInboundQuery q when q.ContratoAccesoId == contrato => new[] { copia },
            ObtenerDocumentosInboundQuery q when q.ContratoAccesoId == contrato => new[] { original },
            ValidarEvidenciaInboundCommand => Result.Exito(),
            _ => throw new NotSupportedException()
        });
        Services.AddSingleton<IMediator>(mediador);
        var cut = Render<RevisionIdentidadContrato>(p => p.Add(c => c.ContratoId, contrato)
            .Add(c => c.ClienteEmpresarialId, Guid.NewGuid()));
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().NotContain("12345678Z");
        cut.Find("a").GetAttribute("href").Should().NotContain("X1234567L");
        var validar = cut.FindAll("button").Where(b => b.TextContent.Contains("vuelvo a validar", StringComparison.Ordinal));
        if (!mismoTrabajador)
        {
            cut.Markup.Should().NotContain("X1234567L");
            validar.Should().BeEmpty();
            return;
        }

        cut.Markup.Should().Contain("X1234567L");
        original = original with { TrabajadorDni = "87654321X" };
        await validar.Single().ClickAsync(new MouseEventArgs());
        var orden = mediador.Enviadas.OfType<ValidarEvidenciaInboundCommand>().Should().ContainSingle().Which;
        orden.PorCambioDeIdentidad.Should().BeTrue();
        orden.IdentidadVista!.CoincideCon("X1234567L").Should().BeTrue();
    }
}
