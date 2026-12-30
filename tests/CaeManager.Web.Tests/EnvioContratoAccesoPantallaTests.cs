using System.Globalization;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.QueSeLePedira;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEmpresasContratistas;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerTiposDocumentoParaIncluir;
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
    private void Preparar(MediadorPorFuncion mediador)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<CaeManager.Web.Components.Workspace.ContextWorkspaceService>();
        Services.AddScoped<ResolutorContratosAcceso>();
        Services.AddSingleton<CaeManager.Web.Components.Layout.ILineaInboundVigente>(new LineaContratosDePrueba());
    }

    private static string Fecha(DateOnly fecha) => fecha.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Guardar_envia_el_contrato_con_todo_lo_escrito_en_los_tres_pasos()
    {
        var clienteEmpresarial = Guid.NewGuid();
        var centro = Guid.NewGuid();
        var empresaContratista = Guid.NewGuid();
        var inicio = DiaDeNegocio.Hoy();
        var fin = inicio.AddMonths(3);
        var mediador = new MediadorPorFuncion(peticion => peticion switch
        {
            ObtenerEmpresasContratistasQuery => new[] { new EmpresaContratistaOpcionDto(empresaContratista, "Montajes Sur", "B12345674") },
            ObtenerCentrosParaAltaContratoAccesoQuery =>
                new[] { new CentroParaAltaContratoAccesoDto(centro, "Planta Norte", clienteEmpresarial, "Delta") },
            ObtenerContratosAccesoQuery => Array.Empty<ContratoAccesoDto>(),
            ObtenerDatosDeFilasContratoAccesoQuery => Array.Empty<DatosFilaContratoAccesoDto>(),
            ObtenerQueSeLePediraInboundQuery => Result.Exito(new QueSeLePediraInboundDto(centro, clienteEmpresarial, null, null, [], [])),
            ObtenerTiposDocumentoParaIncluirQuery => Array.Empty<TipoDocumentoParaIncluirDto>(),
            CrearContratoAccesoCommand => Result.Exito(Guid.NewGuid()),
            _ => throw new NotSupportedException(peticion.GetType().Name),
        });
        Preparar(mediador);

        var cut = Render<ContratosAccesoLista>();
        Task PulsarAsync(string texto, string selector = ".drawer-pie button") =>
            cut.FindAll(selector).First(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());
        IElement Campo(string etiqueta) => cut.FindAll("[role=dialog] .campo")
            .Single(c => c.QuerySelector("label")?.TextContent.Trim().StartsWith(etiqueta, StringComparison.Ordinal) == true)
            .QuerySelector("input, select")!;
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

        await PulsarAsync("Dar de alta contrato", "button");
        await cut.Find("[role=dialog] .csa-disparador").ClickAsync(new MouseEventArgs());
        await cut.Find($"[role=dialog] li[role=option][data-valor='{empresaContratista}']").ClickAsync(new MouseEventArgs());
        // B-06: el contacto de la Empresa contratista es obligatorio en el alta; elegir la Empresa lo vacía, así que va después.
        await EscribirAsync(cut.FindAll("[data-pieza=contacto-contratista] input")[0], " Javier Lacasa Pérez ");
        await EscribirAsync(cut.FindAll("[data-pieza=contacto-contratista] input")[1], " administracion@montajessur.example ");
        await PulsarAsync("Continuar al contrato");
        await CambiarAsync(cut.Find($"input[data-centro='{centro}']"), true);
        await EscribirAsync(cut.Find("[data-pieza=nombre-contrato]"), " Mantenimiento anual ");
        await CambiarAsync(cut.FindAll("input[name=alta-tipo]").Single(r => r.ParentElement!.TextContent.Trim() == "Recurrente"), true);
        await cut.FindAll(".campo-fecha input")[0].InputAsync(new ChangeEventArgs { Value = Fecha(inicio) });
        await cut.FindAll(".campo-fecha input")[1].InputAsync(new ChangeEventArgs { Value = Fecha(fin) });
        await cut.FindAll("[role=dialog] button[aria-expanded]").Single(b => b.TextContent.Contains("Límites y subcontratas")).ClickAsync(new MouseEventArgs());
        await EscribirAsync(Campo("Por Empresa contratista"), "12");
        await EscribirAsync(Campo("Por subcontratista"), "3");
        await EscribirAsync(cut.FindAll("[role=dialog] input[type=number]")[2], "4");
        await CambiarAsync(cut.Find("[role=dialog] select"), "2");
        await EscribirAsync(Campo("Motivo"), " Aforo ");
        await CambiarAsync(cut.FindAll("input[name=alta-propia]").Single(r => r.ParentElement!.TextContent.Trim() == "Sí"), true);
        await EscribirAsync(Campo("Notas"), " Turno de tarde ");
        await PulsarAsync("Revisar requisitos");
        cut.WaitForAssertion(() => cut.FindAll("[data-grupo=empresa]").Should().ContainSingle(), TimeSpan.FromSeconds(5));
        mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().BeEmpty();
        await PulsarAsync("Dar de alta contrato");

        var condiciones = new CondicionesContratoAccesoDatos(TipoContratoAcceso.Recurrente, PropiaActividadContrato.Si,
            NivelMaxSubcontrata: 2, CupoTrabajadores: 12, CupoSubcontratas: 4, MotivoCupo: "Aforo")
        { CupoTrabajadoresSubcontratista = 3 };
        var enviada = mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().ContainSingle().Which;
        enviada.OperacionAltaId.Should().NotBeEmpty();
        enviada.Should().BeEquivalentTo(
            new CrearContratoAccesoCommand(clienteEmpresarial, centro, empresaContratista, inicio, fin, "Turno de tarde", condiciones,
                ContactoNombre: "Javier Lacasa Pérez", ContactoCorreo: "administracion@montajessur.example")
            { OperacionAltaId = enviada.OperacionAltaId, Nombre = "Mantenimiento anual", Requisitos = new RequisitosDelAlta() });
    }

    [Theory]
    [InlineData(false, "Elige, para el contrato de Montajes, la nueva fecha de fin.")]
    [InlineData(true, "Elige la nueva fecha de fin del contrato general del Centro. Se conservan los periodos propios de las Empresas contratistas.")]
    public void Renovar_dice_a_quien_alcanza_la_nueva_fecha(bool general, string mensaje)
    {
        Preparar(new MediadorPorFuncion(_ => Result.Exito()));

        var cut = Render<DialogoRenovarContrato>(p => p.Add(d => d.Visible, true).Add(d => d.ContratoId, Guid.NewGuid())
            .Add(d => d.Empresa, "Montajes").Add(d => d.EsGeneral, general));

        cut.Find("[role=dialog]").TextContent.Should().Contain(mensaje);
    }

    [Fact]
    public async Task Renovar_envia_la_version_leida_y_un_conflicto_se_ensena_dentro_y_pide_volver_a_leer()
    {
        var id = Guid.NewGuid();
        var versionLeida = Guid.NewGuid();
        var fin = DiaDeNegocio.Hoy().AddMonths(3);
        var conflicto = ConcurrenciaOptimista.Conflicto("este contrato de acceso");
        var mediador = new MediadorPorFuncion(_ => Result.Fallo(conflicto));
        Preparar(mediador);
        var relecturas = 0;
        var cut = Render<DialogoRenovarContrato>(p => p.Add(d => d.Visible, true).Add(d => d.ContratoId, id)
            .Add(d => d.Version, versionLeida).Add(d => d.FinActual, fin).Add(d => d.OnFallo, () => relecturas++));

        await cut.Find(".campo-fecha input").InputAsync(new ChangeEventArgs { Value = Fecha(fin.AddMonths(1)) });
        mediador.Enviadas.OfType<RenovarContratoAccesoCommand>().Should().BeEmpty();
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Renovar").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<RenovarContratoAccesoCommand>().Should().Equal(
            new RenovarContratoAccesoCommand(id, fin.AddMonths(1), versionLeida));
        cut.Find("[role=dialog]").TextContent.Should().Contain(conflicto.Mensaje);
        relecturas.Should().Be(1, "el padre vuelve a leer el contrato para tener la versión vigente");
    }
}
