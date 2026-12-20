using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.FijarCondicionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosReferenciaVinculo;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Tests;

/// <summary>Vista rápida del contrato de acceso en el Context Workspace y su apertura desde el listado.</summary>
public partial class ContratosAccesoPantallasTests
{
    private const string Paso = "[data-pieza=siguiente-paso]";
    private static readonly Guid OtroContratoId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");

    private ContextWorkspaceService Workspace => Services.GetRequiredService<ContextWorkspaceService>();

    private IRenderedComponent<ContratoAccesoWorkspacePanel> VistaRapida(MediadorDePrueba mediador, string pestana = "informacion")
    {
        Preparar(mediador);
        return Cargada(Render<ContratoAccesoWorkspacePanel>(p => p.Add(c => c.EntidadId, ContratoId).Add(c => c.PestanaActiva, pestana)));
    }

    private static Task PulsarAsync(IRenderedComponent<ContratoAccesoWorkspacePanel> cut, string texto) =>
        cut.FindAll("button").First(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());

    private static Task ConfirmarDialogoAsync(IRenderedComponent<ContratoAccesoWorkspacePanel> cut) =>
        cut.FindAll(".modal-pie button.boton-primario").Single().ClickAsync(new MouseEventArgs());

    private static async Task VincularDesdeVistaAsync(IRenderedComponent<ContratoAccesoWorkspacePanel> cut)
    {
        await PulsarAsync(cut, "Vincular contrato");
        cut.WaitForAssertion(() => cut.Find(".modal-pie button.boton-primario").HasAttribute("disabled").Should().BeFalse());
        await ConfirmarDialogoAsync(cut);
    }

    private static List<string> Rotulos(IRenderedComponent<ContratoAccesoWorkspacePanel> cut) =>
        cut.FindAll("[role=tab]").Select(t => t.TextContent.Trim()).ToList();

    private static ContratoAccesoDto ConParticipacion(ContratoAccesoDto contrato) => contrato with
    {
        Participaciones = [new(Guid.NewGuid(), EmpresaId, EstadoParticipacionContrato.Activa, new DateOnly(2020, 1, 1), null)],
    };

    [Theory]
    [InlineData(Roles.GestorCae, true, "Información,Trabajadores,Documentación,Historial")]
    [InlineData(Roles.GestorCae, false, "Información,Trabajadores,Documentación")]
    [InlineData(Roles.Administrador, true, "Información,Trabajadores,Documentación,Historial")]
    [InlineData(Roles.Consulta, false, "Información,Documentación")]
    public void Cada_persona_ve_solo_las_pestañas_que_puede_consultar(string rol, bool conHistorial, string esperadas)
    {
        this.ConRolDeEscritura(rol);
        var cut = VistaRapida(new MediadorDePrueba { Contratos = [ConParticipacion(Contrato(fin: FinFuturo))], PuedeVerHistorial = conHistorial });

        Rotulos(cut).Should().Equal(esperadas.Split(','));
    }

    [Fact]
    public void Sin_participaciones_que_consultar_no_se_ofrece_el_historial()
    {
        var cut = VistaRapida(new MediadorDePrueba { Contratos = [Contrato(fin: FinFuturo)], PuedeVerHistorial = true });

        Rotulos(cut).Should().NotContain("Historial");
    }

    [Fact]
    public void Una_pestaña_de_la_URL_que_no_se_puede_ver_cae_en_Informacion()
    {
        this.ConRolDeEscritura(Roles.Consulta);

        var cut = VistaRapida(new MediadorDePrueba { Contratos = [Contrato()] }, "trabajadores");

        cut.Find("[role=tab][aria-selected=true]").TextContent.Trim().Should().Be("Información");
        cut.FindAll("[data-pieza=vista-datos]").Should().ContainSingle();
    }

    [Fact]
    public void Consulta_lee_los_datos_sin_ninguna_accion_de_escritura()
    {
        this.ConRolDeEscritura(Roles.Consulta);
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()] };

        var cut = VistaRapida(mediador);

        cut.Find("[data-pieza=vista-datos]").TextContent.Should().Contain("Planta Zaragoza Norte").And.Contain("B12345674");
        cut.Find("a.boton-360").GetAttribute("href").Should().Be($"/inbound/contratos/{ContratoId}");
        cut.FindAll("button[title='Editar contrato'], button[aria-label='Más acciones del contrato']").Should().BeEmpty();
        cut.Find(Paso).TextContent.Should().Contain("Falta vincular la cuenta");
        cut.FindAll($"{Paso} button").Should().BeEmpty();
        mediador.Enviadas.OfType<ObtenerEstadoInvitacionAltaTecQuery>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Activo, true, "Editar fin y notas,Renovar contrato")]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, true, "Editar notas")]
    [InlineData(EstadoContratoAcceso.Suspendido, false, "Editar notas,Renovar contrato")]
    [InlineData(EstadoContratoAcceso.Finalizado, false, "Volver a dar de alta")]
    public async Task Las_acciones_siguen_el_estado_y_nunca_incluyen_Finalizar_ni_Eliminar(EstadoContratoAcceso estado, bool editar, string opciones)
    {
        var contrato = Contrato(estado, fin: FinFuturo) with { EstaAbierto = estado != EstadoContratoAcceso.Finalizado, NotasVisibles = true };
        var cut = VistaRapida(new MediadorDePrueba { Contratos = [contrato] });

        await cut.Find("button[aria-label='Más acciones del contrato']").ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=menuitem]").Select(i => i.TextContent.Trim()).Should().Equal(opciones.Split(','));
        cut.FindAll("button[title='Editar contrato']").Should().HaveCount(editar ? 1 : 0);
    }

    [Fact]
    public void Sin_actividad_los_Trabajadores_dicen_Sin_dato_y_nunca_cero()
    {
        var cut = VistaRapida(new MediadorDePrueba { Contratos = [Contrato()], FallaLaActividad = true });

        cut.Find("[data-pieza=vista-datos]").TextContent.Should().Contain("Sin dato · Cupo de 10").And.NotContain("0 · Cupo");
    }

    [Fact]
    public async Task Sin_coincidencia_por_CIF_cierra_el_dialogo_y_el_recuadro_ofrece_invitar_y_reintentar()
    {
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia);
        var cut = VistaRapida(mediador);
        cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-vincular");

        await VincularDesdeVistaAsync(cut);

        cut.WaitForAssertion(() => cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-coincidencia"));
        cut.FindAll("[data-pieza=dialogo-vincular]").Should().BeEmpty();
        cut.Find(Paso).TextContent.Should().Contain("Sin vincular todavía").And.Contain("B12345674").And.Contain("Invita a Montajes Moncayo S.L.");
        cut.FindAll($"{Paso} button.boton").Select(b => b.TextContent.Trim()).Should().Equal("Enviar invitación al alta", "Reintentar vinculación");

        await PulsarAsync(cut, "Reintentar vinculación");

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=dialogo-vincular]").Should().ContainSingle());
    }

    [Fact]
    public async Task Sin_poder_invitar_el_recuadro_dice_el_estado_de_la_invitacion_y_no_pide_invitar()
    {
        var mediador = ConInvitacion(new(EstadoInvitacionAltaTecInbound.Enviada, Guid.NewGuid(), false, false, Habilitada: true));
        mediador.RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia);
        var cut = VistaRapida(mediador);

        await VincularDesdeVistaAsync(cut);

        cut.WaitForAssertion(() => cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-coincidencia"));
        cut.Find(Paso).TextContent.Should().Contain("Se ha enviado la invitación al alta.").And.NotContain("Invita a");
        cut.FindAll($"{Paso} button.boton").Select(b => b.TextContent.Trim()).Should().Equal("Reintentar vinculación");
    }

    [Fact]
    public async Task El_atajo_sin_coincidencia_no_habla_del_CIF_y_sigue_en_el_dialogo()
    {
        var mediador = new MediadorDePrueba
        {
            Contratos = [SinVincular()],
            RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia),
            Referencia = new ContratoReferenciaVinculoDto(Guid.NewGuid(), CentroId, new DateOnly(2026, 1, 1), null),
        };
        var cut = VistaRapida(mediador);

        await VincularDesdeVistaAsync(cut);

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("Confirmar"));
        cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-vincular");
    }

    [Fact]
    public async Task Tras_el_limite_de_consultas_el_contrato_sigue_Sin_vincular()
    {
        var cut = VistaRapida(new MediadorDePrueba { Contratos = [SinVincular()], RespuestaVinculo = Result.Fallo(CotejoLimite) });

        await VincularDesdeVistaAsync(cut);

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("Limite"));
        cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-vincular");
    }

    private static Error CotejoLimite => CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista.CotejoCifErrores.LimiteSuperado;

    [Fact]
    public async Task Tras_vincular_lo_confirma_avisa_al_listado_y_lo_olvida_al_cambiar_de_contrato()
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular(), Contrato(id: OtroContratoId)] };
        mediador.AlVincular = () => mediador.Contratos = [SinVincular() with { Vinculado = true }, Contrato(id: OtroContratoId)];
        var cut = VistaRapida(mediador);
        var avisos = new List<(EntidadWorkspace, Guid)>();
        Workspace.OnEntidadGuardada += (tipo, id) => avisos.Add((tipo, id));

        await VincularDesdeVistaAsync(cut);

        cut.WaitForAssertion(() => cut.Find(Paso).TextContent.Should().Contain("Vinculado").And.Contain("Montajes Moncayo S.L. ha quedado vinculada a este contrato.").And.NotContain("ya ve"));
        cut.FindAll($"{Paso} button").Should().BeEmpty();
        avisos.Should().Equal((EntidadWorkspace.ContratoAcceso, ContratoId));
        var comando = mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Single();
        comando.Version.Should().Be(VersionContrato);
        comando.CifConfirmado.Should().Be("B12345674");

        cut.Render(p => p.Add(c => c.EntidadId, OtroContratoId));
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=vista-datos]").Should().ContainSingle());
        cut.Render(p => p.Add(c => c.EntidadId, ContratoId));
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=vista-datos]").Should().ContainSingle());

        cut.FindAll(Paso).Should().BeEmpty("el aviso solo dura mientras el panel sigue en ese contrato");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_respuesta_tardia_no_toca_el_contrato_que_se_abrio_despues(bool vinculado)
    {
        var espera = new TaskCompletionSource();
        var mediador = new MediadorDePrueba
        {
            Contratos = [SinVincular(), SinVincular() with { Id = OtroContratoId }],
            EsperaVinculo = espera,
            RespuestaVinculo = vinculado ? Result.Exito() : Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia),
        };
        var cut = VistaRapida(mediador);
        var avisos = new List<Guid>();
        Workspace.OnEntidadGuardada += (_, id) => avisos.Add(id);
        await PulsarAsync(cut, "Vincular contrato");
        cut.WaitForAssertion(() => cut.Find(".modal-pie button.boton-primario").HasAttribute("disabled").Should().BeFalse());
        var vinculo = ConfirmarDialogoAsync(cut);
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().ContainSingle());

        cut.Render(p => p.Add(c => c.EntidadId, OtroContratoId));
        cut.WaitForAssertion(() => cut.FindAll(Paso).Should().ContainSingle());
        espera.SetResult();
        await vinculo;

        cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-vincular");
        cut.FindAll("[data-pieza=dialogo-vincular]").Should().BeEmpty();
        avisos.Should().Equal(vinculado ? [ContratoId] : [], "el listado sí se entera de lo que cambió");
    }

    [Theory]
    [InlineData("12345678Z")]
    [InlineData("X1234567L")]
    public async Task Con_DNI_o_NIE_la_vista_invita_y_nunca_ofrece_vincular(string documento)
    {
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.CifEmpresaContratista = documento;
        var cut = VistaRapida(mediador);

        cut.Find(Paso).GetAttribute("data-paso").Should().Be("persona-fisica");
        cut.FindAll($"{Paso} button.boton").Select(b => b.TextContent.Trim()).Should().Equal("Enviar invitación al alta");

        await PulsarAsync(cut, "Enviar invitación al alta");
        mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().BeEmpty("antes se confirma");
        await ConfirmarDialogoAsync(cut);

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().ContainSingle());
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().BeEmpty();
        mediador.Enviadas.OfType<VincularComoEnContratoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Con_el_envio_incierto_no_se_vuelve_a_ofrecer_la_invitacion()
    {
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.CifEmpresaContratista = "12345678Z";
        mediador.InvitarAsync = _ => throw new TimeoutException();
        var cut = VistaRapida(mediador);

        await PulsarAsync(cut, "Enviar invitación al alta");
        await ConfirmarDialogoAsync(cut);

        cut.WaitForAssertion(() => cut.Find($"{Paso} [role=alert]").TextContent.Should().Contain("No sabemos si la invitación se ha enviado."));
        cut.FindAll($"{Paso} button.boton").Should().BeEmpty();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, "Se ha enviado la invitación al alta.")]
    [InlineData(false, "No sabemos si la invitación se ha enviado.")]
    public async Task Un_cambio_del_listado_durante_el_envio_no_calla_el_resultado_ni_vuelve_a_ofrecer_la_invitacion(bool responde, string esperado)
    {
        var envio = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.CifEmpresaContratista = "12345678Z";
        mediador.InvitarAsync = _ => envio.Task;
        var cut = VistaRapida(mediador);
        await PulsarAsync(cut, "Enviar invitación al alta");
        var confirmacion = ConfirmarDialogoAsync(cut);
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().ContainSingle());
        var lecturas = mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Count();

        mediador.Contratos = [SinVincular() with { FechaFin = new DateOnly(2100, 6, 30) }];
        await cut.InvokeAsync(() => Workspace.NotificarEntidadGuardada(EntidadWorkspace.ContratoAcceso, ContratoId));

        mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(lecturas, "se relee cuando el envío responde");
        cut.FindAll("[role=dialog]").Should().ContainSingle("el envío sigue en curso");
        if (responde)
        {
            mediador.LeerInvitacionAsync = _ => Task.FromResult<EstadoInvitacionAltaTecDto?>(
                new(EstadoInvitacionAltaTecInbound.Enviada, Guid.NewGuid(), false, false, Habilitada: true));
            envio.SetResult(Result.Exito());
        }
        else
        {
            envio.SetException(new TimeoutException());
        }

        await confirmacion;

        cut.WaitForAssertion(() => cut.Find("[data-pieza=vista-datos]").TextContent.Should().Contain("30/06/2100"));
        cut.Find(Paso).TextContent.Should().Contain(esperado);
        cut.FindAll($"{Paso} button.boton").Should().BeEmpty();
        mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(EstadoInvitacionAltaTecInbound.Enviada, "Se ha enviado la invitación al alta.")]
    [InlineData(EstadoInvitacionAltaTecInbound.Fallida, "No se ha podido enviar la invitación al alta.")]
    [InlineData(EstadoInvitacionAltaTecInbound.ResultadoIncierto, "No podemos confirmar si se ha enviado la invitación.")]
    public void El_resultado_de_la_invitacion_se_ve_al_reabrir_sin_ofrecer_enviarla(EstadoInvitacionAltaTecInbound estado, string esperado)
    {
        var cut = VistaRapida(ConInvitacion(new(estado, Guid.NewGuid(), false, true, Habilitada: true)));

        cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-vincular");
        cut.Find(Paso).TextContent.Should().Contain(esperado);
        cut.FindAll($"{Paso} button.boton").Select(b => b.TextContent.Trim()).Should().Equal("Vincular contrato");
    }

    [Fact]
    public async Task El_resultado_de_la_invitacion_se_conserva_si_la_relectura_no_trae_el_CIF()
    {
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia);
        var cut = VistaRapida(mediador);
        await VincularDesdeVistaAsync(cut);
        cut.WaitForAssertion(() => cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-coincidencia"));
        mediador.InvitarAsync = _ =>
        {
            mediador.CifEmpresaContratista = "";
            mediador.LeerInvitacionAsync = _ => Task.FromResult<EstadoInvitacionAltaTecDto?>(
                new(EstadoInvitacionAltaTecInbound.Enviada, Guid.NewGuid(), false, false, Habilitada: true));
            return Task.FromResult(Result.Exito());
        };

        await PulsarAsync(cut, "Enviar invitación al alta");
        await ConfirmarDialogoAsync(cut);

        cut.WaitForAssertion(() => cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-vincular"));
        cut.Find(Paso).TextContent.Should().Contain("Se ha enviado la invitación al alta.");
    }

    // ------------------------------------------------------------ El panel dentro del Context Workspace

    private const string MasAcciones = "button[aria-label='Más acciones del contrato']";

    private async Task<IRenderedComponent<ContextWorkspace>> MarcoDesdeElListadoAsync(IRenderedComponent<ContratosAccesoLista> lista)
    {
        var marco = Render<ContextWorkspace>();
        await lista.Find("tr[data-contrato]").ClickAsync(new MouseEventArgs());
        marco.WaitForAssertion(() => marco.FindAll("[data-pieza=vista-datos]").Should().ContainSingle());
        return marco;
    }

    private IRenderedComponent<ContratosAccesoLista> ListadoInteractivo(MediadorDePrueba mediador)
    {
        Preparar(mediador);
        SetRendererInfo(new Microsoft.AspNetCore.Components.RendererInfo("Server", isInteractive: true));
        return Cargada(Render<ContratosAccesoLista>());
    }

    [Fact]
    public async Task Al_dejar_de_verse_el_contrato_el_panel_avisa_y_se_cierra_sin_conservar_la_razon_social()
    {
        MediadorDePrueba mediador = null!;
        mediador = new MediadorDePrueba
        {
            Contratos = [Contrato(fin: FinFuturo)],
            RespuestaCondiciones = _ =>
            {
                mediador.Contratos = [];
                return Result.Fallo(Error.Crear("ContratoAcceso.NoEncontrado", "No se encuentra el contrato."));
            },
        };
        var marco = await MarcoDesdeElListadoAsync(ListadoInteractivo(mediador));
        marco.Find("[data-pieza=vista-datos]").TextContent.Should().NotBeEmpty();
        marco.Markup.Should().Contain("Montajes Moncayo");
        marco.Find("aside").GetAttribute("aria-label").Should().EndWith("Contrato de acceso", "el marco no lleva nunca la razón social");
        await marco.Find("button[title='Editar contrato']").ClickAsync(new MouseEventArgs());

        await marco.Find(".drawer-pie button.boton-primario").ClickAsync(new MouseEventArgs());

        // El aviso común de ficha no disponible lo dice en un mensaje y cierra el panel: no queda marco con el nombre.
        marco.WaitForAssertion(() => Workspace.EstaAbierto.Should().BeFalse());
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle(m => m.Mensaje == "Esa ficha ya no está disponible.");
        marco.Markup.Should().NotContain("Moncayo");
    }

    [Fact]
    public async Task Renovar_desde_el_listado_actualiza_la_Vista_rapida_abierta()
    {
        MediadorDePrueba mediador = null!;
        mediador = new MediadorDePrueba
        {
            Contratos = [Contrato(fin: FinFuturo)],
            Renovar = c =>
            {
                mediador.Contratos = [Contrato(fin: c.NuevaFechaFin)];
                return Result.Exito();
            },
        };
        var lista = ListadoInteractivo(mediador);
        var marco = await MarcoDesdeElListadoAsync(lista);
        marco.Find("[data-pieza=vista-datos]").TextContent.Should().Contain("31/12/2099");

        await lista.FindAll("tr[data-contrato] button").First(b => b.TextContent.Trim() == "Renovar").ClickAsync(new MouseEventArgs());
        await lista.Find("[role=dialog] .campo-fecha input").InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "30/06/2100" });
        await lista.Find(".modal-pie button.boton-primario").ClickAsync(new MouseEventArgs());

        marco.WaitForAssertion(() => marco.Find("[data-pieza=vista-datos]").TextContent.Should().Contain("30/06/2100"));
        lista.WaitForAssertion(() => lista.Find("tr[data-contrato]").TextContent.Should().Contain("30/06/2100"));
        lista.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public async Task Escape_cierra_primero_el_menu_y_despues_el_panel()
    {
        var marco = await MarcoDesdeElListadoAsync(ListadoInteractivo(new MediadorDePrueba { Contratos = [Contrato(fin: FinFuturo)] }));
        await marco.Find(MasAcciones).ClickAsync(new MouseEventArgs());

        await marco.Find("[role=menuitem]").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        marco.FindAll("[role=menuitem]").Should().BeEmpty();
        Workspace.EstaAbierto.Should().BeTrue("ese Escape era del menú");

        await marco.Find(MasAcciones).KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        Workspace.EstaAbierto.Should().BeFalse("con el menú cerrado, Escape es del panel");
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Activo, "Editar fin y notas", "Cancelar")]
    [InlineData(EstadoContratoAcceso.Activo, "Renovar contrato", "Cancelar")]
    [InlineData(EstadoContratoAcceso.Activo, "Renovar contrato", "Renovar")]
    [InlineData(EstadoContratoAcceso.Finalizado, "Volver a dar de alta", "Cancelar")]
    public async Task Al_cerrar_un_dialogo_abierto_desde_el_menu_el_foco_vuelve_a_Mas_acciones(EstadoContratoAcceso estado, string opcion, string cierre)
    {
        var cut = VistaRapida(new MediadorDePrueba
        {
            Contratos = [Contrato(estado, fin: FinFuturo) with { EstaAbierto = estado != EstadoContratoAcceso.Finalizado, NotasVisibles = true }],
        });
        await cut.Find(MasAcciones).ClickAsync(new MouseEventArgs());
        await PulsarAsync(cut, opcion);
        if (cierre == "Renovar")
            await cut.Find("[role=dialog] .campo-fecha input").InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "30/06/2100" });
        var focos = Focos().Count;

        await PulsarAsync(cut, cierre);

        cut.WaitForAssertion(() => Focos().Should().HaveCount(focos + 1));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        var disparador = (Microsoft.AspNetCore.Components.ElementReference)typeof(MenuAcciones)
            .GetField("_disparador", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(cut.FindComponent<MenuAcciones>().Instance)!;
        Focos()[^1].Arguments[0].Should().BeOfType<Microsoft.AspNetCore.Components.ElementReference>().Which.Id.Should().Be(disparador.Id);
    }

    private List<JSRuntimeInvocation> Focos() =>
        JSInterop.Invocations.Where(i => i.Identifier == "Blazor._internal.domWrapper.focus").ToList();

    [Fact]
    public async Task Si_el_contrato_deja_de_verse_al_guardar_las_condiciones_el_panel_cierra_el_formulario_y_lo_dice()
    {
        MediadorDePrueba mediador = null!;
        mediador = new MediadorDePrueba
        {
            Contratos = [Contrato(fin: FinFuturo)],
            RespuestaCondiciones = _ =>
            {
                mediador.Contratos = [];
                return Result.Fallo(Error.Crear("ContratoAcceso.NoEncontrado", "No se encuentra el contrato."));
            },
        };
        var cut = VistaRapida(mediador);
        await cut.Find("button[title='Editar contrato']").ClickAsync(new MouseEventArgs());

        await cut.Find(".drawer-pie button.boton-primario").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindComponents<PanelNoEncontrado>().Should().ContainSingle());
        mediador.Enviadas.OfType<FijarCondicionesContratoAccesoCommand>().Should().ContainSingle();
        cut.FindAll(".drawer-pie").Should().BeEmpty();
        cut.FindAll("[data-pieza=vista-datos]").Should().BeEmpty();
    }

    [Fact]
    public async Task Cerrar_el_panel_con_un_vinculo_en_curso_avisa_al_listado_y_no_vuelve_a_leer()
    {
        var espera = new TaskCompletionSource();
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], EsperaVinculo = espera };
        var cut = VistaRapida(mediador);
        var avisos = new List<Guid>();
        Workspace.OnEntidadGuardada += (_, id) => avisos.Add(id);
        await PulsarAsync(cut, "Vincular contrato");
        cut.WaitForAssertion(() => cut.Find(".modal-pie button.boton-primario").HasAttribute("disabled").Should().BeFalse());
        var vinculo = ConfirmarDialogoAsync(cut);
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().ContainSingle());
        var lecturas = mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Count();

        await DisposeComponentsAsync();
        espera.SetResult();
        await vinculo;

        avisos.Should().Equal(ContratoId);
        mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(lecturas);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_el_contrato_ya_no_admite_el_vinculo_el_dialogo_se_cierra_aunque_fallen_los_nombres(bool fallanLosNombres)
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], RespuestaVinculo = Result.Fallo(Error.Crear("X.Interno", "detalle")) };
        var cut = VistaRapida(mediador);
        await PulsarAsync(cut, "Vincular contrato");
        cut.WaitForAssertion(() => cut.Find(".modal-pie button.boton-primario").HasAttribute("disabled").Should().BeFalse());
        mediador.Contratos = [SinVincular() with { Vinculado = true }];
        mediador.FallanLosNombres = fallanLosNombres;

        await ConfirmarDialogoAsync(cut);

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=dialogo-vincular]").Should().BeEmpty());
        cut.FindAll(Paso).Should().BeEmpty();
    }

    [Fact]
    public void Si_el_contrato_no_se_ve_o_falla_la_lectura_el_panel_lo_dice()
    {
        var cut = VistaRapida(new MediadorDePrueba { Contratos = [] });
        cut.FindComponents<PanelNoEncontrado>().Should().ContainSingle();

        cut = Cargada(Render<ContratoAccesoWorkspacePanel>(p => p.Add(c => c.EntidadId, OtroContratoId)));
        cut.FindComponents<PanelNoEncontrado>().Should().ContainSingle();
    }

    [Fact]
    public async Task Con_error_de_lectura_se_puede_reintentar()
    {
        var falla = true;
        var cut = VistaRapida(new MediadorDePrueba
        {
            LeerContratoAsync = _ => falla ? throw new InvalidOperationException() : Task.FromResult<ContratoAccesoDto?>(Contrato()),
        });
        cut.Markup.Should().Contain("No se pudo cargar el contrato de acceso");
        falla = false;

        await PulsarAsync(cut, "Reintentar");

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=vista-datos]").Should().ContainSingle());
    }

    // ------------------------------------------------------------ Apertura desde el listado

    [Theory]
    [InlineData(Roles.GestorCae, true)]
    [InlineData(Roles.GestorCae, false)]
    [InlineData(Roles.Consulta, false)]
    public async Task La_fila_y_su_boton_abren_la_Vista_rapida_y_el_nombre_conserva_el_enlace_a_la_ficha(string rol, bool conLaFila)
    {
        this.ConRolDeEscritura(rol);
        Preparar(Contrato(fin: FinFuturo));
        var cut = Cargada(Render<ContratosAccesoLista>());

        await cut.Find(conLaFila ? "tr[data-contrato]" : "button[aria-label='Vista rápida del contrato de Montajes Moncayo S.L.']")
            .ClickAsync(new MouseEventArgs());

        Workspace.Pila.Should().ContainSingle().Which.Should().Be(
            new WorkspaceFrame(EntidadWorkspace.ContratoAcceso, ContratoId, "Contrato de acceso", "informacion"));
        cut.WaitForAssertion(() => cut.Find("tr[data-contrato]").ClassList.Should().Contain("fila-enfocada"));
        cut.Find("a.enlace-nombre-fila").GetAttribute("href").Should().Be($"/inbound/contratos/{ContratoId}");
    }

    [Fact]
    public async Task El_nombre_y_las_acciones_de_la_fila_no_abren_ademas_la_Vista_rapida()
    {
        Preparar(Contrato(fin: FinFuturo));
        var cut = Cargada(Render<ContratosAccesoLista>());

        var enlace = () => cut.Find("a.enlace-nombre-fila").ClickAsync(new MouseEventArgs());
        await enlace.Should().ThrowAsync<MissingEventHandlerException>("el clic no llega a la fila");
        await cut.FindAll("tr[data-contrato] button").First(b => b.TextContent.Trim() == "Renovar").ClickAsync(new MouseEventArgs());

        Workspace.Pila.Should().BeEmpty();
    }

    [Fact]
    public async Task Lo_que_se_guarda_en_la_Vista_rapida_recarga_el_listado_con_sus_filtros()
    {
        var activo = Contrato(fin: FinFuturo);
        var mediador = Preparar(new MediadorDePrueba { Contratos = [activo, Contrato(EstadoContratoAcceso.Suspendido, fin: FinFuturo, id: OtroContratoId)] });
        var cut = Cargada(Render<ContratosAccesoLista>());
        await cut.FindAll(".franja-estado-boton").First(b => b.TextContent.Contains("Suspendido")).ClickAsync(new MouseEventArgs());
        cut.FindAll("tbody tr").Should().ContainSingle();
        mediador.Contratos = [activo with { Estado = EstadoContratoAcceso.Suspendido }, mediador.Contratos[1]];

        await cut.InvokeAsync(() => Workspace.NotificarEntidadGuardada(EntidadWorkspace.ContratoAcceso, ContratoId));

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2, "el filtro «Suspendido» sigue puesto y ahora cumplen los dos"));
        var lecturas = mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Count();
        await cut.InvokeAsync(() => Workspace.NotificarEntidadGuardada(EntidadWorkspace.Documento, ContratoId));
        cut.Instance.Dispose();
        await cut.InvokeAsync(() => Workspace.NotificarEntidadGuardada(EntidadWorkspace.ContratoAcceso, ContratoId));
        mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Should().HaveCount(lecturas);
    }

    [Fact]
    public async Task Lo_que_cambia_el_listado_se_vuelve_a_leer_en_la_Vista_rapida()
    {
        var mediador = new MediadorDePrueba { Contratos = [Contrato(fin: FinFuturo)] };
        var cut = VistaRapida(mediador);
        mediador.Contratos = [Contrato(fin: new DateOnly(2100, 6, 30))];

        await cut.InvokeAsync(() => Workspace.NotificarEntidadGuardada(EntidadWorkspace.ContratoAcceso, ContratoId));

        cut.WaitForAssertion(() => cut.Find("[data-pieza=vista-datos]").TextContent.Should().Contain("30/06/2100"));
    }

    [Theory]
    [InlineData("es-ES")]
    [InlineData("ca-ES")]
    public void Los_textos_de_la_Vista_rapida_existen_en_los_dos_idiomas(string cultura)
    {
        using var _ = new CulturaTemporal(cultura);
        var textos = Services.GetRequiredService<IStringLocalizer<TextosContratosAcceso>>();

        // Sin recurso de reserva: una clave que falte en catalán no se da por buena con el texto castellano.
        var propios = new System.Resources.ResourceManager(typeof(TextosContratosAcceso)).GetResourceSet(
            cultura == "es-ES" ? System.Globalization.CultureInfo.InvariantCulture : System.Globalization.CultureInfo.GetCultureInfo(cultura),
            createIfNotExists: true, tryParents: false)!;

        foreach (var clave in (string[])["PasoVincularTexto", "PasoSinCoincEstado", "BotonReintentarVinculo", "PasoVinculadoTexto", "MotivoSinVincular",
                     "VistaRapida", "VistaRapidaAria", "VistaEditar", "VistaVolverADarDeAlta", "VistaSinDato", "VistaErrorCarga", "VistaPestanaInformacion",
                     "VistaPestanaDocumentacion", "VistaPestanaHistorial", "VistaTrabajadoresTexto", "VistaAbrirTrabajadores", "VistaDocumentacionTexto",
                     "VistaAbrirRequerimientos", "VistaInvReabrir"])
        {
            propios.GetString(clave).Should().NotBeNullOrWhiteSpace(clave);
            textos[clave].Value.Should().NotContainAny("Tenant", "TCE", "TEC", "Inbound", "Outbound");
        }

        textos["PasoVinculadoTexto", "Andamios"].Value.Should().Be(cultura == "es-ES"
            ? "Andamios ha quedado vinculada a este contrato." : "Andamios ha quedat vinculada a aquest contracte.");
        textos["PasoVincularTexto"].Value.Should().Be(cultura == "es-ES"
            ? "Sin vincular, la Empresa contratista no ve este contrato ni puede enviarte documentos."
            : "Sense vincular, l'Empresa contractista no veu aquest contracte ni et pot enviar documents.");
    }
}
