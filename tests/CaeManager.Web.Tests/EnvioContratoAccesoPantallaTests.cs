using System.Globalization;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEmpresasContratistas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public sealed class EnvioContratoAccesoPantallaTests : BunitContext
{
    [Fact]
    public async Task Guardar_envia_el_contrato_y_renovar_conserva_la_version_leida()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
        var clienteEmpresarial = Guid.NewGuid();
        var centro = Guid.NewGuid();
        var empresaContratista = Guid.NewGuid();
        var id = Guid.NewGuid();
        var versionLeida = Guid.NewGuid();
        var versionVigente = Guid.NewGuid();
        var inicio = DiaDeNegocio.Hoy();
        var fin = inicio.AddMonths(3);
        var nuevoFin = fin.AddMonths(1);
        var conflicto = ConcurrenciaOptimista.Conflicto("este contrato de acceso");
        ContratoAccesoDto? contrato = null;

        var mediador = new MediadorPorFuncion(peticion =>
        {
            switch (peticion)
            {
                case ObtenerEmpresasContratistasQuery:
                    return new[] { new EmpresaContratistaOpcionDto(empresaContratista, "Montajes Sur", "B12345674") };
                case ObtenerCentrosParaSelectorQuery:
                    return new[] { new CentroSelectorDto(centro, "Planta Norte", "Delta", "Delta", clienteEmpresarial) };
                case ObtenerContratosAccesoQuery { SoloProximosAVencer: true }:
                    return Array.Empty<ContratoAccesoDto>();
                case ObtenerContratosAccesoQuery:
                    return contrato is null ? Array.Empty<ContratoAccesoDto>() : new[] { contrato };
                case ObtenerDatosDeFilasContratoAccesoQuery:
                    return new[] { new DatosFilaContratoAccesoDto(id, "Montajes Sur", "B12345674", "Planta Norte", "Delta") };
                case CrearContratoAccesoCommand:
                    contrato = new ContratoAccesoDto(id, clienteEmpresarial, centro, empresaContratista, inicio, fin,
                        null, true, true, "Turno de tarde", versionLeida, EstadoContratoAcceso.Activo,
                        TipoContratoAcceso.Recurrente, PropiaActividadContrato.Si, 2, 12, 4, "Aforo", []);
                    return Result.Exito(id);
                case RenovarContratoAccesoCommand when contrato is not null:
                    contrato = contrato with { Version = versionVigente };
                    return Result.Fallo(conflicto);
                default:
                    throw new NotSupportedException(peticion.GetType().Name);
            }
        });
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ResolutorContratosAcceso>();
        Services.AddScoped<IActividadDeContratoAcceso, ActividadDeContratoAccesoNoDisponible>();

        var cut = Render<ContratosAccesoLista>();
        Task PulsarAsync(string texto, string selector = "[role=dialog] button") =>
            cut.FindAll(selector).First(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());
        // CampoTexto notifica con debounce de 300 ms; el desenfoque lo vuelca de inmediato, como al pulsar el botón en el navegador.
        static void Escribir(IElement campo, string valor)
        {
            campo.Input(valor);
            campo.Blur();
        }
        static string Fecha(DateOnly fecha) => fecha.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

        await PulsarAsync("Dar de alta", "button");
        cut.Find("[role=dialog] select").Change(empresaContratista.ToString());
        await PulsarAsync("Continuar");
        cut.FindAll("[role=dialog] select")[0].Change(centro.ToString());
        cut.FindAll("input[name=alta-tipo]").Single(r => r.ParentElement!.TextContent.Trim() == "Recurrente").Change(true);
        cut.FindAll(".campo-fecha input")[0].Input(Fecha(inicio));
        cut.FindAll(".campo-fecha input")[1].Input(Fecha(fin));
        Escribir(cut.FindAll("[role=dialog] input[type=number]")[0], "12");
        Escribir(cut.FindAll("[role=dialog] input[type=number]")[1], "4");
        cut.FindAll("[role=dialog] select")[1].Change("2");
        Escribir(cut.FindAll("[role=dialog] .campo > input[type=text]")[0], " Aforo ");
        cut.FindAll("input[name=alta-propia]").Single(r => r.ParentElement!.TextContent.Trim() == "Sí").Change(true);
        Escribir(cut.FindAll("[role=dialog] .campo > input[type=text]")[1], " Turno de tarde ");
        await PulsarAsync("Continuar");
        mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().BeEmpty();
        await PulsarAsync("Dar de alta contrato de acceso");

        var condiciones = new CondicionesContratoAccesoDatos(TipoContratoAcceso.Recurrente, PropiaActividadContrato.Si,
            NivelMaxSubcontrata: 2, CupoTrabajadores: 12, CupoSubcontratas: 4, MotivoCupo: "Aforo");
        mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().Equal(
            new CrearContratoAccesoCommand(clienteEmpresarial, centro, empresaContratista, inicio, fin, "Turno de tarde", condiciones));

        await PulsarAsync("Renovar", "tbody button");
        cut.Find("[role=dialog] .campo-fecha input").Input(Fecha(nuevoFin));
        mediador.Enviadas.OfType<RenovarContratoAccesoCommand>().Should().BeEmpty();
        await PulsarAsync("Renovar");

        mediador.Enviadas.OfType<RenovarContratoAccesoCommand>().Should().Equal(
            new RenovarContratoAccesoCommand(id, nuevoFin, versionLeida));
        cut.Find("[role=dialog]").TextContent.Should().Contain(conflicto.Mensaje);
        cut.FindComponent<DialogoRenovarContrato>().Instance.Version.Should().Be(versionVigente);
    }
}
