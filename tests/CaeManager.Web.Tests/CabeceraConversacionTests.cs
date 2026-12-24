using Bunit;
using Bunit.TestDoubles;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Features.Comunicaciones.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// La cabecera de la conversación abierta (lienzo Pulida-Bandeja, banda L-19 y selectores L-20). Fija lo que ya hacía la cabecera en línea de la
/// bandeja (copiar enlace, canal, estado, Cliente empresarial, selectores por rol, rótulos) y lo que añade el lienzo: «Volver a la bandeja» con
/// texto, Nº de ticket, plazo, abrir la siguiente conversación y el orden Asignada a, Estado, Prioridad. «Tercero» del lienzo no se implementa.
/// </summary>
public class CabeceraConversacionTests : BunitContext
{
    private static readonly Guid ClienteId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid GestorId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public CabeceraConversacionTests()
    {
        Services.AddLogging().AddLocalization();
        AddAuthorization().SetAuthorized("elena").SetRoles(Roles.GestorCae);
    }

    private static ConversacionDetalleDto Detalle(
        Guid? clienteId = null, string? razonSocial = "Constructora Ebro", EstadoConversacion estado = EstadoConversacion.Abierta,
        CanalConversacion canal = CanalConversacion.Correo, PrioridadConversacion prioridad = PrioridadConversacion.Normal,
        long ticket = 0, bool informativa = false) =>
        new(Guid.NewGuid(), clienteId, razonSocial, "Rechazo del portal", estado, null, null, DateTime.UtcNow,
            [], [], [], [], Guid.NewGuid(), canal, null, null, null, informativa, null, prioridad, ticket);

    private IRenderedComponent<CabeceraConversacion> Render(
        ConversacionDetalleDto? detalle = null, bool conAcciones = true, Action<ComponentParameterCollectionBuilder<CabeceraConversacion>>? mas = null) =>
        Render<CabeceraConversacion>(ps =>
        {
            ps.Add(p => p.Detalle, detalle ?? Detalle(ClienteId));
            ps.Add(p => p.ConAcciones, conAcciones);
            mas?.Invoke(ps);
        });

    private EventCallback Llamada(Action alLlamar) => EventCallback.Factory.Create(this, alLlamar);

    private static string[] Rotulos(IRenderedComponent<CabeceraConversacion> cut) =>
        cut.FindAll(".bandeja-centro-acciones label").Select(l => l.TextContent.Trim()).ToArray();

    private static AngleSharp.Dom.IElement Selector(IRenderedComponent<CabeceraConversacion> cut, string rotulo) =>
        cut.FindAll(".bandeja-centro-acciones select").Single(s => s.ParentElement!.QuerySelector("label")?.TextContent.Trim() == rotulo);

    // ---- Lo que ya tenía la cabecera en línea ----

    [Fact]
    public void El_desplegable_de_Cliente_empresarial_tiene_nombre_accesible()
    {
        var cut = Render(Detalle(clienteId: null, razonSocial: null));

        cut.FindAll("select").Select(s => s.GetAttribute("aria-label"))
            .Should().ContainSingle(nombre => nombre != null).Which.Should().Be("Asignar Cliente empresarial");
    }

    [Fact]
    public void El_asunto_va_en_el_h2_de_la_fila_del_titulo()
    {
        Render().Find(".bandeja-centro-titulo-fila h2").TextContent.Trim().Should().Be("Rechazo del portal");
    }

    [Fact]
    public async Task Copiar_enlace_es_un_boton_con_nombre_accesible_que_avisa_a_la_pagina()
    {
        var copiado = 0;
        var cut = Render(mas: ps => ps.Add(p => p.OnCopiarEnlace, Llamada(() => copiado++)));

        var boton = cut.Find(".bandeja-centro-copiar-enlace");
        boton.GetAttribute("aria-label").Should().Be("Copiar enlace a esta conversación");
        await boton.ClickAsync(new());

        copiado.Should().Be(1);
    }

    [Theory]
    [InlineData(CanalConversacion.Correo, "Correo", "bandeja-badge-canal-correo")]
    [InlineData(CanalConversacion.WhatsApp, "WhatsApp", "bandeja-badge-canal-whatsapp")]
    public void El_canal_se_rotula_y_se_distingue_por_clase(CanalConversacion canal, string texto, string clase)
    {
        var badge = Render(Detalle(ClienteId, canal: canal)).Find(".bandeja-badge-canal");

        badge.TextContent.Trim().Should().Be(texto);
        badge.ClassList.Should().Contain(clase);
    }

    [Fact]
    public void El_estado_pendiente_de_respuesta_externa_conserva_el_rotulo_del_Interlocutor()
    {
        var cut = Render(Detalle(ClienteId, estado: EstadoConversacion.EsperandoRespuestaExterna));

        cut.Find(".bandeja-centro-meta").TextContent.Should().Contain("Esperando respuesta del Interlocutor");
        Selector(cut, "Estado").QuerySelectorAll("option").Select(o => o.TextContent.Trim())
            .Should().Contain("Esperando respuesta del Interlocutor");
    }

    [Fact]
    public void El_Cliente_empresarial_se_nombra_o_se_dice_que_falta()
    {
        Render(Detalle(ClienteId, "Constructora Ebro")).Find(".bandeja-centro-subtitulo").TextContent.Trim().Should().Be("Constructora Ebro");
        Render(Detalle(null, razonSocial: null)).Find(".bandeja-centro-subtitulo").TextContent.Trim().Should().Be("Sin Cliente empresarial asignado");
    }

    [Fact]
    public void Una_conversacion_informativa_antes_de_la_gestion_CAE_lo_dice_en_la_banda()
    {
        Render(Detalle(ClienteId, informativa: true)).Find(".bandeja-centro-meta").TextContent
            .Should().Contain("Contexto de negocio — sin gestión CAE todavía");
        Render().Find(".bandeja-centro-meta").TextContent.Should().NotContain("Contexto de negocio");
    }

    [Fact]
    public void Las_herramientas_de_la_pagina_van_en_la_fila_de_acciones_aunque_no_haya_selectores()
    {
        var cut = Render(conAcciones: false, mas: ps => ps.Add(p => p.Herramientas, b => b.AddMarkupContent(0, "<i class=\"herramienta\"></i>")));

        cut.FindAll(".bandeja-centro-acciones .herramienta").Should().ContainSingle();
        cut.FindAll("select").Should().BeEmpty();
    }

    [Fact]
    public void Con_Cliente_empresarial_hay_tres_selectores_en_el_orden_del_lienzo_y_sin_Tercero()
    {
        var cut = Render();

        Rotulos(cut).Should().Equal("Asignada a", "Estado", "Prioridad");
        cut.FindAll(".bandeja-centro-acciones select").Should().HaveCount(3);
        // «Tercero» (Centro, Mutua, Servicio de prevención) queda fuera hasta que Chris decida el modelo.
        cut.FindAll(".bandeja-centro-acciones option").Select(o => o.TextContent.Trim())
            .Should().NotContain(["Centro", "Mutua", "Servicio de prevención"]);
    }

    [Fact]
    public void Sin_Cliente_empresarial_se_ofrece_asignarlo_y_no_asignar_la_conversacion()
    {
        var cut = Render(Detalle(null, razonSocial: null), mas: ps => ps
            .Add(p => p.ClientesSelector, [new ClienteSelectorDto(ClienteId, "Constructora Ebro")]));

        Rotulos(cut).Should().Equal("Estado", "Prioridad");
        cut.FindAll(".bandeja-centro-acciones option").Select(o => o.TextContent.Trim()).Should().Contain(["Asignar Cliente empresarial…", "Constructora Ebro"]);
        cut.FindAll(".bandeja-centro-acciones button").Single(b => b.TextContent.Trim() == "Asignar").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task Asignar_Cliente_empresarial_se_habilita_con_una_eleccion_y_avisa_a_la_pagina()
    {
        var pulsaciones = 0;
        var pintado = Detalle(null, razonSocial: null);
        var cut = Render(pintado, mas: ps => ps
            .Add(p => p.ClientesSelector, [new ClienteSelectorDto(ClienteId, "Constructora Ebro")])
            .Add(p => p.ClienteTriage, new EleccionClienteEmpresarial(pintado.Id, pintado.Version, ClienteId).Valor)
            .Add(p => p.OnAsignarCliente, EventCallback.Factory.Create(this, () => pulsaciones++)));

        await cut.FindAll(".bandeja-centro-acciones button").Single(b => b.TextContent.Trim() == "Asignar").ClickAsync(new());

        pulsaciones.Should().Be(1);
    }

    [Fact]
    public void Cada_opcion_de_Cliente_empresarial_lleva_la_version_del_detalle_pintado()
    {
        var pintado = Detalle(null, razonSocial: null) with { Version = Guid.NewGuid() };
        var cut = Render(pintado, mas: ps => ps
            .Add(p => p.ClientesSelector, [new ClienteSelectorDto(ClienteId, "Constructora Ebro")]));

        cut.FindAll(".bandeja-centro-acciones select")[0].QuerySelectorAll("option")
            .Select(o => EleccionClienteEmpresarial.Leer(o.GetAttribute("value")))
            .Should().Equal(null, new EleccionClienteEmpresarial(pintado.Id, pintado.Version, ClienteId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("5b1c2d4e-0000-4000-8000-000000000001")]
    [InlineData("5b1c2d4e-0000-4000-8000-000000000001:5b1c2d4e-0000-4000-8000-000000000001")]
    [InlineData("::5b1c2d4e-0000-4000-8000-000000000001")]
    public void Un_valor_al_que_le_falta_una_parte_no_es_una_eleccion(string? valor) =>
        EleccionClienteEmpresarial.Leer(valor).Should().BeNull();

    [Fact]
    public async Task Elegir_un_Cliente_empresarial_entrega_el_valor_de_la_opcion_a_la_pagina_y_habilita_Asignar_solo_con_eleccion()
    {
        string? elegido = null;
        var sinEleccion = Render(Detalle(null, razonSocial: null), mas: ps => ps
            .Add(p => p.ClientesSelector, [new ClienteSelectorDto(ClienteId, "Constructora Ebro")]));
        sinEleccion.FindAll(".bandeja-centro-acciones button").Single(b => b.TextContent.Trim() == "Asignar").HasAttribute("disabled").Should().BeTrue();

        var cut = Render(Detalle(null, razonSocial: null), mas: ps => ps
            .Add(p => p.ClientesSelector, [new ClienteSelectorDto(ClienteId, "Constructora Ebro")])
            .Add(p => p.ClienteTriage, ClienteId.ToString())
            .Add(p => p.ClienteTriageChanged, EventCallback.Factory.Create<string>(this, v => elegido = v)));

        cut.FindAll(".bandeja-centro-acciones button").Single(b => b.TextContent.Trim() == "Asignar").HasAttribute("disabled").Should().BeFalse();
        await cut.Find(".bandeja-centro-acciones select").ChangeAsync(new() { Value = ClienteId.ToString() });

        elegido.Should().Be(ClienteId.ToString());
    }

    [Fact]
    public void Mientras_se_asigna_el_Cliente_empresarial_el_boton_Asignar_queda_en_curso()
    {
        var cut = Render(Detalle(null, razonSocial: null), mas: ps => ps
            .Add(p => p.ClientesSelector, [new ClienteSelectorDto(ClienteId, "Constructora Ebro")])
            .Add(p => p.ClienteTriage, ClienteId.ToString())
            .Add(p => p.AsignandoCliente, true));

        cut.FindAll(".bandeja-centro-acciones button").Single(b => b.TextContent.Trim().StartsWith("Asignar")).HasAttribute("disabled").Should().BeTrue();
        cut.FindAll(".bandeja-centro-acciones select")[0].HasAttribute("disabled").Should().BeTrue("elegir otro mientras se envía no cambia lo enviado");
    }

    [Fact]
    public void Las_prioridades_son_Normal_Urgente_y_Critica_y_ninguna_mas()
    {
        var opciones = Selector(Render(), "Prioridad").QuerySelectorAll("option").Select(o => o.TextContent.Trim()).ToArray();

        opciones.Should().Equal("Normal", "Urgente", "Crítica");
    }

    [Fact]
    public void El_estado_Cerrada_se_ve_pero_no_se_puede_elegir_y_las_transiciones_prohibidas_se_deshabilitan()
    {
        var opciones = Selector(Render(Detalle(ClienteId, estado: EstadoConversacion.Resuelta)), "Estado").QuerySelectorAll("option");

        opciones.Single(o => o.TextContent.Trim() == "Cerrada").HasAttribute("disabled").Should().BeTrue();
        opciones.Single(o => o.TextContent.Trim() == "Abierta").HasAttribute("disabled").Should().BeFalse();
        opciones.Single(o => o.TextContent.Trim() == "En espera de tercero").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void Pendiente_solo_se_ofrece_si_es_el_estado_actual()
    {
        var sinPendiente = Selector(Render(), "Estado").QuerySelectorAll("option").Select(o => o.TextContent.Trim());
        var conPendiente = Selector(Render(Detalle(ClienteId, estado: EstadoConversacion.Pendiente)), "Estado").QuerySelectorAll("option").Select(o => o.TextContent.Trim());

        sinPendiente.Should().NotContain("Pendiente");
        conPendiente.Should().Contain("Pendiente");
    }

    [Fact]
    public async Task Cambiar_estado_prioridad_y_asignacion_entregan_el_valor_elegido_a_la_pagina()
    {
        string? estado = null, prioridad = null, ejecutivo = null;
        var cut = Render(mas: ps => ps
            .Add(p => p.Ejecutivos, [new EjecutivoSelectorDto(GestorId, "Marta Ruiz")])
            .Add(p => p.OnCambiarEstado, EventCallback.Factory.Create<string>(this, v => estado = v))
            .Add(p => p.OnCambiarPrioridad, EventCallback.Factory.Create<string>(this, v => prioridad = v))
            .Add(p => p.OnCambiarEjecutivo, EventCallback.Factory.Create<string>(this, v => ejecutivo = v)));

        await Selector(cut, "Estado").ChangeAsync(new() { Value = "Resuelta" });
        await Selector(cut, "Prioridad").ChangeAsync(new() { Value = "Critica" });
        await Selector(cut, "Asignada a").ChangeAsync(new() { Value = GestorId.ToString() });

        estado.Should().Be("Resuelta");
        prioridad.Should().Be("Critica");
        ejecutivo.Should().Be(GestorId.ToString());
        Selector(cut, "Asignada a").QuerySelectorAll("option").Select(o => o.TextContent.Trim()).Should().Equal("Sin asignar", "Marta Ruiz");
    }

    [Fact]
    public void Mientras_se_cambia_algo_su_selector_queda_deshabilitado()
    {
        var cut = Render(mas: ps => ps.Add(p => p.CambiandoEstado, true).Add(p => p.CambiandoPrioridad, true).Add(p => p.CambiandoEjecutivo, true));

        cut.FindAll(".bandeja-centro-acciones select").Should().OnlyContain(s => s.HasAttribute("disabled"));
    }

    [Fact]
    public void Fuera_de_la_vista_de_Clientes_la_cabecera_solo_informa()
    {
        var cut = Render(conAcciones: false);

        cut.FindAll("select").Should().BeEmpty();
        cut.Find(".bandeja-centro-titulo-fila h2").Should().NotBeNull();
    }

    [Fact]
    public void El_rol_de_Consulta_no_ve_selectores_pero_si_volver_y_siguiente()
    {
        using var consulta = new BunitContext();
        consulta.Services.AddLogging().AddLocalization();
        consulta.AddAuthorization().SetAuthorized("lectura").SetRoles(Roles.Consulta);

        var cut = consulta.Render<CabeceraConversacion>(ps => ps.Add(p => p.Detalle, Detalle(ClienteId)).Add(p => p.ConAcciones, true));

        cut.FindAll("select").Should().BeEmpty();
        cut.FindAll(".bandeja-volver").Should().ContainSingle();
        cut.FindAll(".cabecera-siguiente").Should().ContainSingle();
    }

    // ---- Lo que añade el lienzo (L-19) ----

    [Fact]
    public async Task Volver_a_la_bandeja_tiene_texto_visible_y_avisa_a_la_pagina()
    {
        var vueltas = 0;
        var cut = Render(mas: ps => ps.Add(p => p.OnVolver, Llamada(() => vueltas++)));

        var volver = cut.Find(".bandeja-volver");
        volver.TextContent.Trim().Should().Be("Volver a la bandeja de entrada");
        await volver.ClickAsync(new());

        vueltas.Should().Be(1);
    }

    [Fact]
    public void El_numero_de_ticket_va_junto_al_asunto_y_cero_significa_sin_numero()
    {
        var con = Render(Detalle(ClienteId, ticket: 4821)).Find(".bandeja-centro-titulo-fila .cabecera-ticket");
        con.TextContent.Trim().Should().Be("Nº 4821");
        con.GetAttribute("title").Should().Be("Número de ticket");

        Render(Detalle(ClienteId, ticket: 0)).FindAll(".cabecera-ticket").Should().BeEmpty();
    }

    [Fact]
    public void El_plazo_sale_de_lo_que_dice_el_servidor_y_sin_plazo_no_se_pinta()
    {
        var vencido = Render(mas: ps => ps.Add(p => p.SlaRestante, TimeSpan.FromMinutes(-25)).Add(p => p.VencimientoSlaUtc, DateTime.UtcNow.AddMinutes(-25)));
        var plazo = vencido.Find(".bandeja-centro-meta .plazo-conversacion");
        plazo.TextContent.Trim().Should().Be("Fuera de plazo · 25 min");
        plazo.ClassList.Should().Contain("plazo-conversacion-vencido");

        Render().FindAll(".plazo-conversacion").Should().BeEmpty();
    }

    [Fact]
    public async Task Abrir_la_siguiente_conversacion_es_un_boton_de_icono_con_nombre_accesible()
    {
        var siguientes = 0;
        var cut = Render(mas: ps => ps.Add(p => p.OnSiguiente, Llamada(() => siguientes++)));

        var boton = cut.Find(".cabecera-siguiente");
        boton.GetAttribute("aria-label").Should().Be("Abrir la siguiente conversación");
        boton.TextContent.Trim().Should().BeEmpty();
        boton.HasAttribute("disabled").Should().BeFalse();
        await boton.ClickAsync(new());

        siguientes.Should().Be(1);
    }

    [Fact]
    public void Sin_siguiente_conversacion_el_boton_de_icono_queda_deshabilitado()
    {
        Render(mas: ps => ps.Add(p => p.SiguienteDeshabilitado, true)).Find(".cabecera-siguiente").HasAttribute("disabled").Should().BeTrue();
    }
}
