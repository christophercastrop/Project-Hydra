using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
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
        cut.FindAll("a[title='Editar contrato'], button[aria-label='Más acciones del contrato']").Should().BeEmpty();
        cut.Find(Paso).TextContent.Should().Contain("Falta vincular la cuenta");
        cut.FindAll($"{Paso} a, {Paso} button").Should().BeEmpty();
        mediador.Enviadas.OfType<ObtenerEstadoInvitacionAltaTecQuery>().Should().BeEmpty();
    }

    private static string Ficha => $"/inbound/contratos/{ContratoId}";

    /// <summary>Las acciones de la ficha siguen siendo enlaces a ella, y abrir y recorrer el panel no envía ningún comando.</summary>
    [Theory]
    [InlineData(EstadoContratoAcceso.Activo, true, "Editar fin y notas,Renovar contrato")]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, true, "Editar notas")]
    [InlineData(EstadoContratoAcceso.Suspendido, false, "Editar notas,Renovar contrato")]
    [InlineData(EstadoContratoAcceso.Finalizado, false, "")]
    public async Task Las_acciones_siguen_el_estado_y_llevan_a_la_ficha_sin_enviar_nada(EstadoContratoAcceso estado, bool editar, string opciones)
    {
        var contrato = ConParticipacion(Contrato(estado, fin: FinFuturo)) with
        { EstaAbierto = estado != EstadoContratoAcceso.Finalizado, NotasVisibles = true, Vinculado = false };
        var mediador = new MediadorDePrueba { Contratos = [contrato], PuedeVerHistorial = true };
        var cut = VistaRapida(mediador);

        cut.FindAll("a[title='Editar contrato']").Select(a => a.GetAttribute("href")).Should().Equal(editar ? [$"{Ficha}?editar=true"] : []);
        if (opciones.Length == 0)
        {
            cut.FindAll(MasAcciones).Should().BeEmpty();
        }
        else
        {
            await cut.Find(MasAcciones).ClickAsync(new MouseEventArgs());
            cut.FindAll("[role=menuitem]").Select(i => i.TextContent.Trim()).Should().Equal(opciones.Split(','));
            cut.FindAll("[role=menuitem]").Should().OnlyContain(i => i.GetAttribute("href") == Ficha);
        }

        foreach (var pestana in (string[])["trabajadores", "documentacion", "historial"])
            cut.Render(p => p.Add(c => c.PestanaActiva, pestana));

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        mediador.Enviadas.Select(p => p.GetType().Name).Should().NotContain(nombre => nombre.EndsWith("Command"));
    }

    [Theory]
    [InlineData("trabajadores", "Trabajadores")]
    [InlineData("documentacion", "Requerimientos")]
    public void Trabajadores_y_Documentacion_llevan_a_su_pestana_de_la_ficha(string pestana, string destino)
    {
        var cut = VistaRapida(new MediadorDePrueba { Contratos = [Contrato(fin: FinFuturo)] }, pestana);

        cut.Find("[role=tabpanel] a.boton").GetAttribute("href").Should().Be($"{Ficha}?pestana={destino}");
    }

    [Fact]
    public void Si_falla_la_lista_de_Trabajadores_del_historial_se_dice_y_se_reintenta_al_volver_a_la_pestana()
    {
        var falla = true;
        var mediador = new MediadorDePrueba
        {
            Contratos = [ConParticipacion(Contrato(fin: FinFuturo))],
            PuedeVerHistorial = true,
            LeerAsignacionesAsync = () => falla
                ? throw new InvalidOperationException("sin asignaciones")
                : Task.FromResult<IReadOnlyList<AsignacionContratoAccesoDto>?>([]),
        };
        int Lecturas() => mediador.Enviadas.OfType<ObtenerAsignacionesContratoAccesoQuery>().Count();
        var cut = VistaRapida(mediador, "historial");
        cut.WaitForAssertion(() => cut.Find("[role=tabpanel]").TextContent.Should().Contain("No pudimos cargar la lista de Trabajadores."));

        // Repintar la misma pestaña no repite la lectura, que deja traza en la Empresa contratista.
        cut.Render(p => p.Add(c => c.PestanaActiva, "historial"));
        Lecturas().Should().Be(1);

        falla = false;
        cut.Render(p => p.Add(c => c.PestanaActiva, "informacion"));
        cut.Render(p => p.Add(c => c.PestanaActiva, "historial"));

        cut.WaitForAssertion(() => Lecturas().Should().Be(2));
        cut.WaitForAssertion(() => cut.Find("[role=tabpanel]").TextContent.Should().NotContain("No pudimos cargar la lista de Trabajadores."));
    }

    [Fact]
    public void Sin_vinculo_los_Trabajadores_no_llevan_a_una_lista_que_la_ficha_no_tiene()
    {
        var cut = VistaRapida(new MediadorDePrueba { Contratos = [SinVincular()] }, "trabajadores");

        cut.FindAll("[role=tabpanel] a").Should().BeEmpty();
        cut.Find("[role=tabpanel]").TextContent.Should().Contain("Este contrato no está unido a la cuenta de Montajes Moncayo S.L. en TALVEG.");
    }

    [Fact]
    public void Sin_actividad_los_Trabajadores_dicen_Sin_dato_y_nunca_cero()
    {
        var cut = VistaRapida(new MediadorDePrueba { Contratos = [Contrato()], FallaLaActividad = true });

        cut.Find("[data-pieza=vista-datos]").TextContent.Should().Contain("Sin dato · Límite de 10").And.NotContain("0 · Límite");
    }

    [Theory]
    [InlineData("12345678Z")]
    [InlineData("X1234567L")]
    public void Con_DNI_o_NIE_la_vista_invita_y_nunca_ofrece_vincular(string documento)
    {
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.CifEmpresaContratista = documento;
        var cut = VistaRapida(mediador);

        cut.Find(Paso).GetAttribute("data-paso").Should().Be("persona-fisica");
        var accion = cut.FindAll($"{Paso} .boton").Should().ContainSingle().Subject;
        accion.TextContent.Trim().Should().Be("Enviar invitación al alta");
        accion.GetAttribute("href").Should().Be(Ficha);
    }

    [Theory]
    [InlineData(EstadoInvitacionAltaTecInbound.Enviada, "Se ha enviado la invitación al alta.")]
    [InlineData(EstadoInvitacionAltaTecInbound.Fallida, "No se ha podido enviar la invitación al alta.")]
    [InlineData(EstadoInvitacionAltaTecInbound.ResultadoIncierto, "No podemos confirmar si se ha enviado la invitación.")]
    public void El_resultado_de_la_invitacion_se_ve_sin_ofrecer_enviarla(EstadoInvitacionAltaTecInbound estado, string esperado)
    {
        var cut = VistaRapida(ConInvitacion(new(estado, Guid.NewGuid(), false, true, Habilitada: true)));

        cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-vincular");
        cut.Find(Paso).TextContent.Should().Contain(esperado);
        var accion = cut.FindAll($"{Paso} .boton").Should().ContainSingle().Subject;
        accion.TextContent.Trim().Should().Be("Vincular contrato");
        accion.HasAttribute("href").Should().BeFalse("vincular se hace en el propio panel");
    }

    // ------------------------------------------------------------ Vincular desde la vista rápida

    private const string DialogoVinculo = "[data-pieza=dialogo-vincular]";

    private static async Task ConfirmarVinculoAsync(IRenderedComponent<ContratoAccesoWorkspacePanel> cut)
    {
        await PulsarAsync(cut, "Vincular contrato");
        cut.WaitForAssertion(() => cut.Find(DialogoVinculo));
        await cut.Find(".modal-pie button.boton-primario").ClickAsync(new MouseEventArgs());
    }

    private static List<string> AccionesDelPaso(IRenderedComponent<ContratoAccesoWorkspacePanel> cut, string variante) =>
        cut.FindAll($"{Paso} button.boton-{variante}").Select(b => b.TextContent.Trim()).ToList();

    [Fact]
    public async Task Vincular_desde_la_vista_rapida_pide_confirmacion_y_ensena_el_resultado()
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()] };
        mediador.AlVincular = () => mediador.Contratos = [Contrato(fin: FinFuturo)];
        var cut = VistaRapida(mediador);

        await PulsarAsync(cut, "Vincular contrato");
        cut.WaitForAssertion(() => cut.Find(DialogoVinculo));
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().BeEmpty("antes se confirma");
        await cut.Find(".modal-pie button.boton-primario").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find(Paso).GetAttribute("data-paso").Should().Be("vinculado"));
        cut.Find(Paso).GetAttribute("role").Should().Be("status");
        cut.Find(Paso).TextContent.Should().Contain("Vinculado").And.Contain("Montajes Moncayo S.L. ya ve este contrato.");
        cut.FindAll(DialogoVinculo).Should().BeEmpty();
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().ContainSingle()
            .Which.CifConfirmado.Should().Be("B12345674");
    }

    /// <summary>
    /// «Sin cuenta» y «CIF sin acreditar» llegan como el mismo resultado (lo comprueba la prueba de la función en base de datos): la
    /// pantalla nombra las dos causas sin afirmar ninguna.
    /// </summary>
    [Fact]
    public async Task Sin_coincidencia_la_vista_nombra_las_dos_causas_y_deja_invitar_o_reintentar()
    {
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia);
        var cut = VistaRapida(mediador);

        await ConfirmarVinculoAsync(cut);

        cut.WaitForAssertion(() => cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-coincidencia"));
        cut.FindAll(DialogoVinculo).Should().BeEmpty();
        cut.Find($"{Paso} p").TextContent.Should().Be(
            "Ahora no se puede vincular ninguna organización con el CIF B12345674. " +
            "Lo más habitual es que no tenga cuenta o que falte acreditar su CIF. El contrato sigue dado de alta.");
        AccionesDelPaso(cut, "primario").Should().Equal("Enviar invitación al alta");
        AccionesDelPaso(cut, "secundario").Should().Equal("Reintentar vinculación");

        await PulsarAsync(cut, "Reintentar vinculación");
        cut.WaitForAssertion(() => cut.Find(DialogoVinculo).GetAttribute("data-fase").Should().Be("Confirmar"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_no_hubo_conexion_con_el_correo_se_dice_que_no_salio_y_se_puede_reintentar(bool enLaVistaRapida)
    {
        var version = Guid.NewGuid();
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia);
        mediador.InvitarAsync = _ =>
        {
            mediador.LeerInvitacionAsync = _ => Task.FromResult<EstadoInvitacionAltaTecDto?>(
                new(EstadoInvitacionAltaTecInbound.Fallida, version, false, true, Habilitada: true));
            return Task.FromResult(Result.Fallo(Error.Crear(FalloCorreoSinEnvio.SinConexion, "interno")));
        };
        string texto;
        if (enLaVistaRapida)
        {
            var cut = VistaRapida(mediador);
            await ConfirmarVinculoAsync(cut);
            cut.WaitForAssertion(() => cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-coincidencia"));
            await PulsarAsync(cut, "Enviar invitación al alta");
            await cut.Find(".modal-pie button.boton-primario").ClickAsync(new MouseEventArgs());
            cut.WaitForAssertion(() => AccionesDelPaso(cut, "primario").Should().Equal(ReintentarInvitacion));
            texto = cut.Find(Paso).TextContent;
        }
        else
        {
            var cut = DetalleSinVincular(mediador);
            await AbrirInvitacionAsync(cut);
            await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());
            cut.WaitForAssertion(() => cut.Find($"{Invitacion} button").TextContent.Trim().Should().Be(ReintentarInvitacion));
            texto = cut.Find(Invitacion).TextContent;
        }

        texto.Should().NotContain("No se ha podido completar la solicitud", "se sabe que no salió y no hay nada que revisar en el contrato");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_un_envio_fallido_que_no_se_puede_repetir_se_dicen_las_dos_cosas(bool enElDialogo)
    {
        const string fallida = "No se ha podido enviar la invitación al alta.";
        const string motivo = "No se puede enviar la invitación porque la Empresa contratista de este contacto ya no está en el contrato de acceso.";
        var mediador = ConInvitacion(new(EstadoInvitacionAltaTecInbound.Fallida, Guid.NewGuid(), false, false, Habilitada: true,
            MotivoSinInvitacionAltaTec.EmpresaFuera));
        mediador.RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia);
        if (enElDialogo)
        {
            var ficha = DetalleSinVincular(mediador);
            await AbrirVincularAsync(ficha);
            await PrincipalDelDialogo(ficha).ClickAsync(new MouseEventArgs());
            ficha.WaitForAssertion(() => ficha.Find("[data-pieza=dialogo-vincular]").TextContent.Should().Contain($"{fallida} {motivo}"));
            return;
        }

        var cut = VistaRapida(mediador);
        await ConfirmarVinculoAsync(cut);
        cut.WaitForAssertion(() => cut.Find(Paso).TextContent.Should().Contain(fallida).And.Contain(motivo));
        AccionesDelPaso(cut, "primario").Should().BeEmpty();
    }

    [Fact]
    public async Task La_invitacion_se_envia_desde_el_panel_y_no_se_vuelve_a_ofrecer()
    {
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia);
        mediador.InvitarAsync = _ =>
        {
            mediador.LeerInvitacionAsync = _ => Task.FromResult<EstadoInvitacionAltaTecDto?>(
                new(EstadoInvitacionAltaTecInbound.Enviada, Guid.NewGuid(), false, true, Habilitada: true));
            return Task.FromResult(Result.Exito());
        };
        var cut = VistaRapida(mediador);
        await ConfirmarVinculoAsync(cut);
        cut.WaitForAssertion(() => cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-coincidencia"));

        await PulsarAsync(cut, "Enviar invitación al alta");
        cut.Find(".modal-contenido").TextContent.Should().Contain("Enviaremos un correo a la persona de contacto de Montajes Moncayo S.L.");
        mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().BeEmpty("antes se confirma");
        await cut.Find(".modal-pie button.boton-primario").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find(Paso).TextContent.Should().Contain("Se ha enviado la invitación al alta."));
        AccionesDelPaso(cut, "primario").Should().BeEmpty();
        var orden = mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().ContainSingle().Subject;
        orden.ContratoAccesoId.Should().Be(ContratoId);
        orden.Version.Should().Be(VersionContrato);
    }

    [Fact]
    public async Task Con_el_envio_en_curso_la_confirmacion_no_se_cierra_y_corta_el_Escape()
    {
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia);
        var envio = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.InvitarAsync = _ => envio.Task;
        var cut = VistaRapida(mediador);
        await ConfirmarVinculoAsync(cut);
        cut.WaitForAssertion(() => cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-coincidencia"));
        await PulsarAsync(cut, "Enviar invitación al alta");
        cut.Find(".inbound-sin-caja").Attributes.Should().Contain(a => a.Name.Contains("onkeydown:stoppropagation", StringComparison.OrdinalIgnoreCase),
            "el Escape de la pregunta no debe cerrar el panel");

        var orden = cut.Find(".modal-pie button.boton-primario").ClickAsync(new MouseEventArgs());
        await cut.Find(".modal-cerrar").ClickAsync(new MouseEventArgs());

        cut.FindAll(".modal-contenido").Should().ContainSingle("el correo sigue saliendo");
        envio.SetResult(Result.Exito());
        await orden;
        cut.WaitForAssertion(() => cut.FindAll(".modal-contenido").Should().BeEmpty());
    }

    [Fact]
    public async Task Si_el_envio_de_la_invitacion_falla_sin_respuesta_el_panel_deja_actualizar_su_estado()
    {
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia);
        mediador.InvitarAsync = _ => throw new InvalidOperationException("sin red");
        var cut = VistaRapida(mediador);
        await ConfirmarVinculoAsync(cut);
        cut.WaitForAssertion(() => cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-coincidencia"));
        await PulsarAsync(cut, "Enviar invitación al alta");
        await cut.Find(".modal-pie button.boton-primario").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => AccionesDelPaso(cut, "secundario").Should().Equal("Actualizar", "Reintentar vinculación"));
        AccionesDelPaso(cut, "primario").Should().BeEmpty("puede haber salido");

        await PulsarAsync(cut, "Actualizar");

        cut.WaitForAssertion(() => AccionesDelPaso(cut, "primario").Should().Equal("Enviar invitación al alta"));
        cut.Find(Paso).GetAttribute("data-paso").Should().Be("sin-coincidencia");
    }

    [Fact]
    public async Task Vincular_emite_el_aviso_de_guardado_y_el_resultado_sobrevive_a_una_relectura_fallida()
    {
        var fallar = false;
        var actual = SinVincular();
        var mediador = new MediadorDePrueba
        {
            Contratos = [SinVincular()],
            LeerContratoAsync = _ => fallar ? throw new InvalidOperationException() : Task.FromResult<ContratoAccesoDto?>(actual),
        };
        var cut = VistaRapida(mediador);
        var avisos = new List<Guid>();
        Workspace.OnEntidadGuardada += (_, id) => avisos.Add(id);
        mediador.AlVincular = () => fallar = true;

        await ConfirmarVinculoAsync(cut);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Reintentar"));
        avisos.Should().Equal(ContratoId);
        fallar = false;
        actual = Contrato(fin: FinFuturo);
        await PulsarAsync(cut, "Reintentar");

        cut.WaitForAssertion(() => cut.Find(Paso).GetAttribute("data-paso").Should().Be("vinculado"));
    }

    [Fact]
    public async Task Si_se_retira_la_seleccion_con_el_vinculo_en_curso_su_respuesta_no_vuelve_a_leer()
    {
        var seleccion = new SeleccionRetirable();
        var espera = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], EsperaVinculo = espera };
        Preparar(mediador);
        Services.AddScoped<ITenantActual>(_ => seleccion);
        var cut = Cargada(Render<ContratoAccesoWorkspacePanel>(p => p.Add(c => c.EntidadId, ContratoId)));
        await PulsarAsync(cut, "Vincular contrato");
        cut.WaitForAssertion(() => cut.Find(DialogoVinculo));
        var orden = cut.Find(".modal-pie button.boton-primario").ClickAsync(new MouseEventArgs());
        await Task.Run(seleccion.Retirar);
        cut.WaitForAssertion(() => cut.FindComponents<PanelNoEncontrado>().Should().ContainSingle());
        var lecturas = mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Count();

        espera.SetResult();
        await orden;

        mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(lecturas);
        cut.FindComponents<PanelNoEncontrado>().Should().ContainSingle();
    }

    [Fact]
    public async Task El_punto_de_entrada_abre_la_Vista_rapida_del_contrato()
    {
        Preparar(Contrato(fin: FinFuturo));

        await Workspace.AbrirVistaRapidaDeContratoAsync(ContratoId, Services.GetRequiredService<IStringLocalizer<TextosContratosAcceso>>());

        Workspace.Pila.Should().ContainSingle().Which.Should().Be(
            new WorkspaceFrame(EntidadWorkspace.ContratoAcceso, ContratoId, "Contrato de acceso", "informacion"));
    }

    /// <summary>Un solo contrato nuevo lleva a su siguiente paso. Con varios no hay uno que enseñar, y sin confirmación del alta tampoco.</summary>
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task Al_dar_de_alta_un_solo_contrato_se_abre_su_Vista_rapida(bool dosCentros, bool incierta, bool abre)
    {
        var mediador = new MediadorDePrueba { CentrosAlta = dosCentros ? DosCentros() : [DosCentros()[0]], ConfirmacionAltaIncierta = incierta };
        var cut = await AbrirAltaAsync(mediador);
        await RellenarAltaAsync(cut, "Ana Pérez", "ana@example.com");
        if (dosCentros)
            await MarcarSurAsync(cut);

        await DarDeAltaAsync(cut, dosCentros ? "Dar de alta 2 contratos" : "Dar de alta contrato");

        cut.WaitForAssertion(() =>
        {
            if (incierta)
                cut.Find("[role=dialog]").TextContent.Should().Contain("No se ha podido confirmar el alta");
            else
                cut.FindAll("[role=dialog]").Should().BeEmpty();
            Workspace.Pila.Select(m => (m.Tipo, m.EntidadId)).Should().Equal(
                abre ? [(EntidadWorkspace.ContratoAcceso, ContratoId)] : Array.Empty<(EntidadWorkspace, Guid)>());
        }, TimeSpan.FromSeconds(5));
    }
    [Fact]
    public async Task Si_al_vincular_el_contrato_ya_no_admite_vinculo_la_confirmacion_se_cierra()
    {
        var mediador = new MediadorDePrueba
        {
            Contratos = [SinVincular()],
            RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.CifModificado),
        };
        var cut = VistaRapida(mediador);
        await PulsarAsync(cut, "Vincular contrato");
        cut.WaitForAssertion(() => cut.Find(DialogoVinculo));
        mediador.Contratos = [Contrato(fin: FinFuturo)];

        await cut.Find(".modal-pie button.boton-primario").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll(DialogoVinculo).Should().BeEmpty());
        cut.FindAll(Paso).Should().BeEmpty();
    }

    [Fact]
    public void Si_falla_la_lectura_de_la_invitacion_lo_dice_y_conserva_los_datos()
    {
        var mediador = ConInvitacion(null);
        mediador.LeerInvitacionAsync = _ => throw new InvalidOperationException("sin base de datos");

        var cut = VistaRapida(mediador);

        cut.Find($"{Paso} [role=alert]").TextContent.Should().NotBeNullOrWhiteSpace();
        cut.FindAll("[data-pieza=vista-datos]").Should().ContainSingle();
    }

    // ------------------------------------------------------------ Lecturas que fallan o no traen el contrato

    /// <summary>Rol que cambia con el panel abierto: obliga a una segunda lectura del mismo contrato.</summary>
    private sealed class RolCambiante : AuthenticationStateProvider
    {
        private string _rol = Roles.GestorCae;

        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, _rol)], "test"))));

        public void Cambiar(string rol)
        {
            _rol = rol;
            NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Los_datos_de_una_lectura_no_reaparecen_si_la_siguiente_falla_o_no_trae_el_contrato(bool falla)
    {
        var rol = new RolCambiante();
        Services.AddScoped<AuthenticationStateProvider>(_ => rol);
        var lecturas = 0;
        var segunda = new TaskCompletionSource<ContratoAccesoDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tercera = new TaskCompletionSource<ContratoAccesoDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = VistaRapida(new MediadorDePrueba
        {
            LeerContratoAsync = _ => ++lecturas switch
            {
                1 => Task.FromResult<ContratoAccesoDto?>(Contrato(fin: FinFuturo)),
                2 => segunda.Task,
                _ => tercera.Task,
            },
        });
        cut.Markup.Should().Contain("Moncayo");

        await cut.InvokeAsync(() => rol.Cambiar(Roles.Consulta));

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("esqueleto-lista").And.NotContain("Moncayo"));
        if (falla) segunda.SetException(new InvalidOperationException("sin base de datos"));
        else segunda.SetResult(null);
        if (!falla)
        {
            cut.WaitForAssertion(() => cut.FindComponents<PanelNoEncontrado>().Should().ContainSingle());
            cut.Markup.Should().NotContain("Moncayo");
            lecturas.Should().Be(2);
            return;
        }

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No se pudo cargar el contrato de acceso").And.NotContain("Moncayo"));
        var reintento = PulsarAsync(cut, "Reintentar");
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("esqueleto-lista").And.NotContain("Moncayo"));
        tercera.SetResult(Contrato(fin: FinFuturo));
        await reintento;

        cut.WaitForAssertion(() => cut.Find("[data-pieza=vista-datos]").TextContent.Should().Contain("B12345674"));
        cut.FindAll(MasAcciones).Should().BeEmpty("ahora solo consulta");
    }

    /// <summary>
    /// Retiene la respuesta de la invitación, la última lectura del panel. <c>Pedida</c> avisa de que ya se ha pedido: mientras está
    /// retenida el panel no se repinta, así que <c>WaitForAssertion</c> no volvería a mirar.
    /// </summary>
    private static (Task Pedida, TaskCompletionSource<EstadoInvitacionAltaTecDto?> Respuesta) RetenerInvitacion(MediadorDePrueba mediador)
    {
        var pedida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var respuesta = new TaskCompletionSource<EstadoInvitacionAltaTecDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.LeerInvitacionAsync = _ =>
        {
            pedida.TrySetResult();
            return respuesta.Task;
        };
        return (pedida.Task, respuesta);
    }

    private sealed class SeleccionRetirable : ITenantActual, IAvisoSeleccionRetirada
    {
        private static readonly Guid Seleccionado = Guid.NewGuid();

        public Guid? TenantId { get; private set; } = Seleccionado;
        public event Action<Guid>? TenantSeleccionadoRetirado;
        public bool ConOyentes => TenantSeleccionadoRetirado is not null;

        public void Retirar()
        {
            TenantId = Guid.NewGuid();
            TenantSeleccionadoRetirado?.Invoke(Seleccionado);
        }
    }

    private const string NotaInterna = "Recargo pactado con la Empresa contratista";

    private static ContratoAccesoDto SinVincularConNota() => SinVincular() with { Notas = NotaInterna, NotasVisibles = true };

    /// <summary>
    /// Con la respuesta pendiente, el descarte no se distingue en pantalla: el aviso de ficha no disponible manda sobre los datos. Que una
    /// respuesta anterior no se publica lo prueba el cambio de rol, que pasa por la misma guarda.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Al_retirarse_la_seleccion_el_panel_se_vacia_y_no_vuelve_a_leer(bool pendiente)
    {
        var seleccion = new SeleccionRetirable();
        var mediador = new MediadorDePrueba { Contratos = [SinVincularConNota()] };
        var (pedida, invitacion) = RetenerInvitacion(mediador);
        if (!pendiente) invitacion.SetResult(null);
        Preparar(mediador);
        Services.AddScoped<ITenantActual>(_ => seleccion);
        var avisado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Services.GetRequiredService<ToastService>().OnCambio += () => avisado.TrySetResult();
        var cut = Render<ContratoAccesoWorkspacePanel>(p => p.Add(c => c.EntidadId, ContratoId));
        await pedida.WaitAsync(TimeSpan.FromSeconds(10));
        if (!pendiente) cut.WaitForAssertion(() => cut.Markup.Should().Contain(NotaInterna));

        // Como en producción, el aviso llega fuera del turno del componente.
        await Task.Run(seleccion.Retirar);
        await avisado.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (pendiente)
        {
            // El aviso ya ha salido, así que el siguiente repintado solo puede ser el del final de la lectura retenida.
            var pintados = cut.RenderCount;
            invitacion.SetResult(null);
            cut.WaitForState(() => cut.RenderCount > pintados);
        }

        cut.FindComponents<PanelNoEncontrado>().Should().ContainSingle();
        cut.Markup.Should().NotContain(NotaInterna).And.NotContain("Moncayo");
        mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().ContainSingle("no se vuelve a pedir con otro Tenant");

        cut.Instance.Dispose();
        seleccion.ConOyentes.Should().BeFalse();
    }

    [Fact]
    public async Task Un_cambio_de_rol_durante_la_lectura_descarta_la_respuesta_pedida_con_el_anterior()
    {
        var rol = new RolCambiante();
        Services.AddScoped<AuthenticationStateProvider>(_ => rol);
        var lecturas = 0;
        var segundaPedida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var segunda = new TaskCompletionSource<ContratoAccesoDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mediador = new MediadorDePrueba
        {
            LeerContratoAsync = _ =>
            {
                if (++lecturas == 1) return Task.FromResult<ContratoAccesoDto?>(SinVincularConNota());
                segundaPedida.TrySetResult();
                return segunda.Task;
            },
        };
        var (pedida, invitacion) = RetenerInvitacion(mediador);
        Preparar(mediador);
        var cut = Render<ContratoAccesoWorkspacePanel>(p => p.Add(c => c.EntidadId, ContratoId));
        await pedida.WaitAsync(TimeSpan.FromSeconds(10)); // Ya leyó el rol anterior y tiene la nota.

        await cut.InvokeAsync(() => rol.Cambiar(Roles.Consulta));
        invitacion.SetResult(null);

        // La segunda lectura espera el turno de la primera: cuando se pide, la primera ya se ha procesado.
        await segundaPedida.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cut.InvokeAsync(() => { });
        cut.Markup.Should().Contain("esqueleto-lista").And.NotContain(NotaInterna).And.NotContain("Moncayo");

        segunda.SetResult(SinVincular());
        cut.WaitForAssertion(() => cut.Find("[data-pieza=vista-datos]").TextContent.Should().Contain("Las notas del contrato están ocultas para ti."));
        cut.Markup.Should().NotContain(NotaInterna);
        lecturas.Should().Be(2);
        Rotulos(cut).Should().NotContain("Trabajadores");
        cut.FindAll($"a[title='Editar contrato'], {MasAcciones}, {Paso} a").Should().BeEmpty();
    }

    [Fact]
    public void Una_respuesta_tardia_no_toca_el_contrato_que_se_abrio_despues()
    {
        var primera = new TaskCompletionSource<ContratoAccesoDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Preparar(new MediadorDePrueba
        {
            LeerContratoAsync = id => id == ContratoId ? primera.Task
                : Task.FromResult<ContratoAccesoDto?>(Contrato(fin: FinFuturo, id: OtroContratoId)),
        });
        var cut = Render<ContratoAccesoWorkspacePanel>(p => p.Add(c => c.EntidadId, ContratoId));

        cut.Render(p => p.Add(c => c.EntidadId, OtroContratoId));
        primera.SetResult(null);

        cut.WaitForAssertion(() => cut.Find("a.boton-360").GetAttribute("href").Should().Be($"/inbound/contratos/{OtroContratoId}"));
        cut.FindComponents<PanelNoEncontrado>().Should().BeEmpty();
    }

    [Fact]
    public void Un_enlace_con_el_identificador_vacio_dice_que_la_ficha_no_esta_disponible()
    {
        Preparar(new MediadorDePrueba());

        var cut = Render<ContratoAccesoWorkspacePanel>(p => p.Add(c => c.EntidadId, Guid.Empty));

        cut.WaitForAssertion(() => cut.FindComponents<PanelNoEncontrado>().Should().ContainSingle());
    }

    [Fact]
    public void Si_el_contrato_no_se_ve_el_panel_lo_dice()
    {
        var cut = VistaRapida(new MediadorDePrueba { Contratos = [] });
        cut.FindComponents<PanelNoEncontrado>().Should().ContainSingle();

        cut = Cargada(Render<ContratoAccesoWorkspacePanel>(p => p.Add(c => c.EntidadId, OtroContratoId)));
        cut.FindComponents<PanelNoEncontrado>().Should().ContainSingle();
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

    [Fact]
    public async Task Dar_de_alta_desde_el_listado_cierra_antes_la_Vista_rapida()
    {
        var lista = ListadoInteractivo(new MediadorDePrueba { Contratos = [Contrato(EstadoContratoAcceso.Finalizado, fin: FinFuturo)] });
        var marco = await MarcoDesdeElListadoAsync(lista);

        await lista.FindAll("button").First(b => b.TextContent.Trim() == "Dar de alta contrato")
            .ClickAsync(new MouseEventArgs());

        lista.WaitForAssertion(() => lista.FindAll("[role=dialog]").Should().ContainSingle());
        Workspace.EstaAbierto.Should().BeFalse("el panel taparía el alta");
        marco.FindAll("aside").Should().BeEmpty();
    }

    // ------------------------------------------------------------ Apertura desde el listado

    [Theory]
    [InlineData(Roles.GestorCae, true)]
    [InlineData(Roles.GestorCae, false)]
    [InlineData(Roles.Consulta, false)]
    public async Task La_fila_y_el_nombre_abren_una_sola_Vista_rapida_y_la_ficha_tiene_su_enlace(string rol, bool conLaFila)
    {
        this.ConRolDeEscritura(rol);
        Preparar(Contrato(fin: FinFuturo));
        var cut = Cargada(Render<ContratosAccesoLista>());

        await cut.Find(conLaFila ? "tr[data-contrato]" : "button.enlace-nombre-fila")
            .ClickAsync(new MouseEventArgs());

        Workspace.Pila.Should().ContainSingle().Which.Should().Be(
            new WorkspaceFrame(EntidadWorkspace.ContratoAcceso, ContratoId, "Contrato de acceso", "informacion"));
        cut.WaitForAssertion(() => cut.Find("tr[data-contrato]").ClassList.Should().Contain("fila-enfocada"));
        cut.Find("td.cac-col-ficha a").GetAttribute("href").Should().Be($"/inbound/contratos/{ContratoId}");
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

        foreach (var clave in (string[])["PasoVincularTexto", "MotivoSinVincular",
                     "VistaRapida", "VistaRapidaAria", "VistaEditar", "VistaSinDato", "VistaErrorCarga", "VistaPestanaInformacion",
                     "VistaPestanaDocumentacion", "VistaPestanaHistorial", "VistaTrabajadoresTexto", "VistaAbrirTrabajadores", "VistaDocumentacionTexto",
                     "VistaAbrirRequerimientos",
                     "VistaSinVincularTodavia", "VistaSinCuentaTexto", "VistaActualizar", "VistaActualizarEstado", "VistaReintentarVinculo", "VistaVinculadoTexto"])
        {
            propios.GetString(clave).Should().NotBeNullOrWhiteSpace(clave);
            textos[clave].Value.Should().NotContainAny("Tenant", "TCE", "TEC", "Inbound", "Outbound");
        }

        textos["PasoVincularTexto"].Value.Should().Be(cultura == "es-ES"
            ? "Sin vincular, la Empresa contratista no ve este contrato ni puede enviarte documentos."
            : "Sense vincular, l'Empresa contractista no veu aquest contracte ni et pot enviar documents.");
    }
}
