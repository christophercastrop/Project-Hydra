using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Web.Tests;

/// <summary>
/// Fase A4 — crear inline desde cualquier selector, sin tener que abandonar
/// la pantalla. A diferencia de CampoBuscarSelect (el combobox del kit, sin
/// creación), SelectorEntidad pinta su propia lista para poder ofrecer una fila de
/// acción ("+ Crear «texto»"). El punto que este archivo protege de verdad:
/// las opciones se seleccionan con @@onmousedown:preventDefault, así que el
/// clic nunca se pierde por un blur de por medio — ver el comentario de
/// cabecera del propio componente.
/// </summary>
public class SelectorEntidadTests : BunitContext
{
    private static readonly IReadOnlyList<OpcionBuscable> TresClientes =
    [
        new("1", "Cadena Industrial Iberia S.A."),
        new("2", "Bebidas del Norte S.A."),
        new("3", "Retail Iberia S.A.")
    ];

    [Fact]
    public async Task Escribir_filtra_las_opciones_por_coincidencia_de_texto()
    {
        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, TresClientes)
            .Add(p => p.Valor, string.Empty));

        await cut.Find("input").InputAsync("iberia");

        var filas = cut.FindAll(".selector-entidad-opcion");
        filas.Should().HaveCount(2);
        cut.Markup.Should().Contain("Cadena Industrial Iberia").And.Contain("Retail Iberia");
        cut.Markup.Should().NotContain("Bebidas del Norte");
    }

    [Fact]
    public async Task Escribir_filtra_sin_mayusculas_ni_tildes_como_el_combobox_del_kit()
    {
        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, [new OpcionBuscable("1", "Construcciones Peñíscola S.L."), new OpcionBuscable("2", "Bebidas del Norte S.A.")])
            .Add(p => p.Valor, string.Empty));

        await cut.Find("input").InputAsync("PENISCOLA");

        cut.FindAll(".selector-entidad-opcion").Should().ContainSingle()
            .Which.TextContent.Should().Contain("Construcciones Peñíscola S.L.");
    }

    [Fact]
    public async Task Escape_con_la_lista_a_la_vista_solo_cierra_la_lista_y_el_siguiente_cierra_el_panel()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var visible = true;
        var cut = Render<Drawer>(p => p
            .Add(x => x.Visible, true)
            .Add(x => x.VisibleChanged, v => visible = v)
            .AddChildContent<SelectorEntidad>(s => s.Add(x => x.Opciones, TresClientes)));
        await cut.Find("input").FocusAsync(new FocusEventArgs());
        cut.FindAll(".selector-entidad-opcion").Should().HaveCount(3);

        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        cut.FindAll(".selector-entidad-opcion").Should().BeEmpty();
        visible.Should().BeTrue("ese Escape era de la lista");

        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        visible.Should().BeFalse("sin lista que cerrar, Escape es del panel");
    }

    [Fact]
    public async Task Escape_sin_opciones_que_ensenar_llega_al_panel()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var visible = true;
        var cut = Render<Drawer>(p => p
            .Add(x => x.Visible, true)
            .Add(x => x.VisibleChanged, v => visible = v)
            .AddChildContent<SelectorEntidad>(s => s.Add(x => x.Opciones, [])));
        await cut.Find("input").FocusAsync(new FocusEventArgs());

        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        visible.Should().BeFalse();
    }

    [Fact]
    public async Task Clicar_una_opcion_notifica_su_Id_y_muestra_su_texto()
    {
        string? valorNotificado = null;

        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, TresClientes)
            .Add(p => p.Valor, string.Empty)
            .Add(p => p.ValorChanged, v => valorNotificado = v));

        await cut.Find("input").InputAsync("Bebidas");
        await cut.Find(".selector-entidad-opcion").ClickAsync();

        valorNotificado.Should().Be("2");
        cut.Find("input").GetAttribute("value").Should().Be("Bebidas del Norte S.A.");
    }

    [Fact]
    public async Task Con_PermiteVaciar_borrar_el_texto_y_salir_deja_el_valor_sin_elegir()
    {
        string? valorNotificado = null;
        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, TresClientes)
            .Add(p => p.Valor, "2")
            .Add(p => p.PermiteVaciar, true)
            .Add(p => p.ValorChanged, v => valorNotificado = v));

        var tecleo = cut.Find("input").InputAsync(string.Empty);
        await cut.Find("input").BlurAsync();
        await tecleo;

        valorNotificado.Should().Be(string.Empty);
    }

    [Fact]
    public async Task Con_PermiteVaciar_salir_de_un_campo_vacio_porque_no_llegaron_las_opciones_no_toca_el_valor()
    {
        // Un catálogo que no cargó: el campo se ve vacío aunque tiene valor. Entrar y salir sin escribir no lo borra.
        string? valorNotificado = null;
        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, [])
            .Add(p => p.Valor, "2")
            .Add(p => p.PermiteVaciar, true)
            .Add(p => p.ValorChanged, v => valorNotificado = v));
        cut.Find("input").GetAttribute("value").Should().BeEmpty();

        await cut.Find("input").FocusAsync();
        await cut.Find("input").BlurAsync();

        valorNotificado.Should().BeNull();
    }

    [Fact]
    public async Task Con_PermiteVaciar_escribir_y_volver_a_escribir_no_vacia_si_el_texto_final_no_esta_vacio()
    {
        string? valorNotificado = null;
        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, TresClientes)
            .Add(p => p.Valor, "2")
            .Add(p => p.PermiteVaciar, true)
            .Add(p => p.ValorChanged, v => valorNotificado = v));

        await cut.Find("input").InputAsync(string.Empty);
        var tecleo = cut.Find("input").InputAsync("Beb");
        await cut.Find("input").BlurAsync();
        await tecleo;

        valorNotificado.Should().BeNull();
        cut.Find("input").GetAttribute("value").Should().Be("Bebidas del Norte S.A.");
    }

    [Fact]
    public async Task Sin_PermiteVaciar_borrar_el_texto_y_salir_vuelve_a_la_opcion_elegida()
    {
        string? valorNotificado = null;
        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, TresClientes)
            .Add(p => p.Valor, "2")
            .Add(p => p.ValorChanged, v => valorNotificado = v));

        var tecleo = cut.Find("input").InputAsync(string.Empty);
        await cut.Find("input").BlurAsync();
        await tecleo;

        valorNotificado.Should().BeNull();
        cut.Find("input").GetAttribute("value").Should().Be("Bebidas del Norte S.A.");
    }

    [Fact]
    public async Task Sin_PermiteCrear_no_aparece_ninguna_fila_de_creacion()
    {
        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, TresClientes)
            .Add(p => p.Valor, string.Empty)
            .Add(p => p.PermiteCrear, false));

        await cut.Find("input").InputAsync("Empresa que no existe");

        cut.FindAll(".selector-entidad-opcion-crear").Should().BeEmpty();
    }

    [Fact]
    public async Task Con_PermiteCrear_y_sin_coincidencia_exacta_aparece_la_fila_de_creacion()
    {
        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, TresClientes)
            .Add(p => p.Valor, string.Empty)
            .Add(p => p.PermiteCrear, true));

        await cut.Find("input").InputAsync("Grúas del Levante");

        cut.Find(".selector-entidad-opcion-crear").TextContent.Should().Contain("Grúas del Levante");
    }

    [Fact]
    public async Task Con_coincidencia_exacta_no_se_ofrece_crear_de_nuevo()
    {
        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, TresClientes)
            .Add(p => p.Valor, string.Empty)
            .Add(p => p.PermiteCrear, true));

        await cut.Find("input").InputAsync("Bebidas del Norte S.A.");

        cut.FindAll(".selector-entidad-opcion-crear").Should().BeEmpty();
    }

    [Fact]
    public async Task Clicar_crear_dispara_OnCrearSolicitado_con_el_texto_escrito()
    {
        string? textoSolicitado = null;

        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, TresClientes)
            .Add(p => p.Valor, string.Empty)
            .Add(p => p.PermiteCrear, true)
            .Add(p => p.OnCrearSolicitado, v => textoSolicitado = v));

        await cut.Find("input").InputAsync("  Grúas del Levante  ");
        await cut.Find(".selector-entidad-opcion-crear").ClickAsync();

        textoSolicitado.Should().Be("Grúas del Levante");
    }

    [Fact]
    public async Task FlechaAbajo_resalta_la_primera_opcion_y_Enter_la_selecciona()
    {
        string? valorNotificado = null;

        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, TresClientes)
            .Add(p => p.Valor, string.Empty)
            .Add(p => p.ValorChanged, v => valorNotificado = v));

        var input = cut.Find("input");
        await input.InputAsync("Iberia");
        await input.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        await input.KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        valorNotificado.Should().Be("1");
    }

    [Fact]
    public async Task Las_flechas_relacionan_el_combobox_con_la_opcion_resaltada_y_cerrar_limpia_la_relacion()
    {
        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, TresClientes)
            .Add(p => p.Valor, string.Empty));

        await cut.Find("input").InputAsync("Iberia");
        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });

        var activaPrimera = cut.Find("input").GetAttribute("aria-activedescendant");
        activaPrimera.Should().NotBeNullOrEmpty();
        var opcionPrimera = cut.Find($"#{activaPrimera}");
        opcionPrimera.GetAttribute("role").Should().Be("option");
        opcionPrimera.GetAttribute("aria-selected").Should().Be("true");

        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });

        var activaSegunda = cut.Find("input").GetAttribute("aria-activedescendant");
        activaSegunda.Should().NotBe(activaPrimera);
        cut.Find($"#{activaSegunda}").GetAttribute("aria-selected").Should().Be("true");

        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        cut.Find("input").GetAttribute("aria-activedescendant").Should().BeNull();
    }

    [Fact]
    public async Task Escape_cierra_la_lista_y_restaura_el_texto_del_valor_actual()
    {
        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, TresClientes)
            .Add(p => p.Valor, "2"));

        var input = cut.Find("input");
        await input.InputAsync("algo escrito a medias");
        await input.KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        cut.FindAll(".selector-entidad-lista").Should().BeEmpty();
        cut.Find("input").GetAttribute("value").Should().Be("Bebidas del Norte S.A.");
    }

    [Fact]
    public async Task Perder_el_foco_sin_elegir_nada_restaura_el_texto_del_valor_actual()
    {
        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, TresClientes)
            .Add(p => p.Valor, "3"));

        var input = cut.Find("input");
        var tecleo = input.InputAsync("texto sin confirmar");
        await input.BlurAsync();
        await tecleo;

        cut.Find("input").GetAttribute("value").Should().Be("Retail Iberia S.A.");
    }

    [Fact]
    public void Cuando_el_padre_cambia_Valor_externamente_el_texto_se_resincroniza()
    {
        // Caso real: se crea la entidad desde el modal inline y el padre
        // fija Valor al nuevo Id — el texto visible debe seguirlo sin que el
        // usuario tenga que volver a buscar.
        var cut = Render<SelectorEntidad>(parametros => parametros
            .Add(p => p.Opciones, TresClientes)
            .Add(p => p.Valor, string.Empty));

        cut.Render(parametros => parametros.Add(p => p.Valor, "1"));

        cut.Find("input").GetAttribute("value").Should().Be("Cadena Industrial Iberia S.A.");
    }
}
