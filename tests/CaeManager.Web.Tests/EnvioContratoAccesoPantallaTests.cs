using System.Globalization;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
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
using Microsoft.AspNetCore.Components;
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
                case ObtenerCentrosParaAltaContratoAccesoQuery:
                    return new[] { new CentroParaAltaContratoAccesoDto(centro, "Planta Norte", clienteEmpresarial, "Delta") };
                case ObtenerContratosAccesoQuery { SoloProximosAVencer: true }:
                    return Array.Empty<ContratoAccesoDto>();
                case ObtenerContratosAccesoQuery:
                    return contrato is null ? Array.Empty<ContratoAccesoDto>() : new[] { contrato };
                case ObtenerContratoAccesoPorIdQuery:
                    return contrato!;
                case ObtenerActividadContratosAccesoQuery:
                    return new Dictionary<Guid, int>();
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
        Services.AddScoped<CaeManager.Web.Components.Workspace.ContextWorkspaceService>();
        Services.AddScoped<ResolutorContratosAcceso>();
        Services.AddScoped<IActividadDeContratoAcceso, ActividadDeContratoAccesoConBackend>();

        var cut = Render<ContratosAccesoLista>();
        Task PulsarAsync(string texto, string selector = "[role=dialog] button") =>
            cut.FindAll(selector).First(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());
        // CampoTexto notifica con debounce de 300 ms; el desenfoque lo vuelca de inmediato, como al pulsar el botón en el navegador.
        // Todo se espera (InputAsync/BlurAsync/ChangeAsync): las variantes síncronas de bUnit no esperan al Dispatcher y,
        // con la máquina cargada, el cambio de un radio buscado justo después de un Blur se perdía (PropiaActividad = null, ARNÉS).
        // Causa raíz de esta clase de carrera: TiposDocumentoVacioPorFiltroTests.Buscar.
        static async Task EscribirAsync(IElement campo, string valor)
        {
            await campo.InputAsync(new ChangeEventArgs { Value = valor });
            await campo.BlurAsync(new FocusEventArgs());
        }
        static Task CambiarAsync(IElement campo, object valor) => campo.ChangeAsync(new ChangeEventArgs { Value = valor });
        static string Fecha(DateOnly fecha) => fecha.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

        await PulsarAsync("Dar de alta", "button");
        await CambiarAsync(cut.Find("[role=dialog] select"), empresaContratista.ToString());
        // B-06: el contacto de la Empresa contratista es obligatorio en el alta; elegir la Empresa lo vacía, así que va después.
        await EscribirAsync(cut.FindAll("[data-pieza=contacto-contratista] input")[0], " Javier Lacasa Pérez ");
        await EscribirAsync(cut.FindAll("[data-pieza=contacto-contratista] input")[1], " administracion@montajessur.example ");
        await PulsarAsync("Continuar");
        await CambiarAsync(cut.FindAll("[role=dialog] select")[0], centro.ToString());
        await CambiarAsync(cut.FindAll("input[name=alta-tipo]").Single(r => r.ParentElement!.TextContent.Trim() == "Recurrente"), true);
        await cut.FindAll(".campo-fecha input")[0].InputAsync(new ChangeEventArgs { Value = Fecha(inicio) });
        await cut.FindAll(".campo-fecha input")[1].InputAsync(new ChangeEventArgs { Value = Fecha(fin) });
        await EscribirAsync(cut.FindAll("[role=dialog] input[type=number]")[0], "12");
        await EscribirAsync(cut.FindAll("[role=dialog] input[type=number]")[1], "4");
        await CambiarAsync(cut.FindAll("[role=dialog] select")[1], "2");
        await EscribirAsync(cut.FindAll("[role=dialog] .campo > input[type=text]")[0], " Aforo ");
        await CambiarAsync(cut.FindAll("input[name=alta-propia]").Single(r => r.ParentElement!.TextContent.Trim() == "Sí"), true);
        await EscribirAsync(cut.FindAll("[role=dialog] .campo > input[type=text]")[1], " Turno de tarde ");
        await PulsarAsync("Continuar");
        mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().BeEmpty();
        await PulsarAsync("Dar de alta contrato de acceso");

        var condiciones = new CondicionesContratoAccesoDatos(TipoContratoAcceso.Recurrente, PropiaActividadContrato.Si,
            NivelMaxSubcontrata: 2, CupoTrabajadores: 12, CupoSubcontratas: 4, MotivoCupo: "Aforo");
        mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().Equal(
            new CrearContratoAccesoCommand(clienteEmpresarial, centro, empresaContratista, inicio, fin, "Turno de tarde", condiciones,
                ContactoNombre: "Javier Lacasa Pérez", ContactoCorreo: "administracion@montajessur.example"));

        // «Renovar» de la fila pide el diálogo a la Vista rápida, que vive en el marco de la aplicación.
        await PulsarAsync("Renovar", "tbody button");
        var vista = Render<ContratoAccesoWorkspacePanel>(p => p.Add(v => v.EntidadId, id));
        vista.WaitForAssertion(() => vista.FindComponents<DialogoRenovarContrato>().Should().ContainSingle());
        await vista.Find("[role=dialog] .campo-fecha input").InputAsync(new ChangeEventArgs { Value = Fecha(nuevoFin) });
        mediador.Enviadas.OfType<RenovarContratoAccesoCommand>().Should().BeEmpty();
        await vista.Find(".modal-pie button.boton-primario").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<RenovarContratoAccesoCommand>().Should().Equal(
            new RenovarContratoAccesoCommand(id, nuevoFin, versionLeida));
        vista.Find("[role=dialog]").TextContent.Should().Contain(conflicto.Mensaje);
        vista.FindComponent<DialogoRenovarContrato>().Instance.Version.Should().Be(versionVigente);
    }
}
