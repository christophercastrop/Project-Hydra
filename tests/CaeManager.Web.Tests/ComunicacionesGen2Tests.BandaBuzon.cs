using Bunit;
using CaeManager.Application.Integraciones.Commands.ReactivarConexion;
using CaeManager.Application.Integraciones.Queries.ObtenerConexionesIntegracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Comunicaciones.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Banda de error de buzón sobre la bandeja (lienzo «Pulida: bandeja de la cartera», L-3, PR-C4; línea 546 del tablero): una
/// <c>alerta-formulario-panel</c> por buzón compartido del Tenant activo en error, con «Reconectar buzón» solo para el Administrador (la acción
/// de «Reconectar» de Buzones: <c>ReactivarConexionCommand</c>). Queda fuera, hasta que haya dato y decisión: el «desde cuándo» y el «Motivo»
/// del lienzo (la lista de conexiones no trae una causa en lenguaje de usuario), la variante «en pausa» (L-57, DN-J) y los buzones de otra
/// Empresa gestionada (lectura entre Tenants).
/// </summary>
public partial class ComunicacionesGen2Tests
{
    private static ConexionIntegracionListaDto BuzonEnError(string nombre, Guid? gestorPropietario = null) =>
        new(Guid.NewGuid(), $"{nombre.Replace(' ', '.').ToLowerInvariant()}@example.invalid", nombre, null, null,
            EstadoConexionIntegracion.ConError, DateTime.UtcNow, gestorPropietario, "permiso retirado");

    private static ConexionIntegracionListaDto BuzonHabilitado(string nombre) =>
        BuzonEnError(nombre) with { Estado = EstadoConexionIntegracion.Habilitada, UltimoError = null };

    private static IReadOnlyList<string> TextosDeBandas(IRenderedComponent<Bandeja> cut) =>
        cut.FindAll("[data-testid=banda-error-buzon]").Select(b => b.QuerySelector("span")!.TextContent.Trim()).ToList();

    [Fact]
    public void Con_un_buzon_en_error_la_banda_sale_sobre_la_lista_con_el_rotulo_del_lienzo()
    {
        this.ConRolDeEscritura(Roles.Administrador);
        var escenario = new Escenario();
        escenario.ConexionesBuzon.Add(BuzonEnError("Oficina Reus"));
        escenario.Conversaciones.Add(Conversacion("Documentación pendiente", ClienteRefrielectric));

        var (cut, _) = Renderizar(escenario);

        var banda = cut.Find("[data-testid=banda-error-buzon]");
        banda.GetAttribute("role").Should().Be("alert");
        banda.ClassList.Should().Contain(["alerta-formulario", "banda-buzon-error"]);
        banda.QuerySelector("svg")!.GetAttribute("aria-hidden").Should().Be("true", "el icono es decorativo: el texto ya lo dice");
        TextosDeBandas(cut).Should().Equal("El buzón Oficina Reus no se está leyendo.");
        var accion = banda.QuerySelector("button")!;
        accion.TextContent.Trim().Should().Be("Reconectar buzón");
        accion.GetAttribute("aria-label").Should().Be("Reconectar el buzón Oficina Reus");
        accion.ClassList.Should().Contain(["boton", "boton-secundario", "boton-pequeno"]);
        // Sobre la lista, tras la cabecera: no dentro del maestro-detalle.
        cut.Find(".bandeja-contenedor").Children.Select(e => e.LocalName + "." + e.ClassList.FirstOrDefault()).Take(3)
            .Should().Equal("header.bandeja-cabecera-pagina", "div.alerta-formulario", "div.bandeja-layout");
        AsuntosVisibles(cut).Should().Equal("Documentación pendiente");
        banda.TextContent.Should().NotContain("Tenant").And.NotContain("ConError").And.NotContain("permiso retirado");
    }

    [Fact]
    public void Sin_ningun_buzon_en_error_no_hay_banda()
    {
        this.ConRolDeEscritura(Roles.Administrador);
        var escenario = new Escenario();
        escenario.ConexionesBuzon.Add(BuzonHabilitado("Oficina Reus"));

        var (cut, _) = Renderizar(escenario);

        cut.FindAll("[data-testid=banda-error-buzon]").Should().BeEmpty();
        cut.FindAll(".banda-buzon-error").Should().BeEmpty();
    }

    [Fact]
    public void El_buzon_personal_en_error_no_se_anuncia_en_la_banda()
    {
        this.ConRolDeEscritura(Roles.Administrador);
        var escenario = new Escenario();
        escenario.ConexionesBuzon.Add(BuzonEnError("Buzón de Lucía", gestorPropietario: Guid.NewGuid()));

        var (cut, _) = Renderizar(escenario);

        cut.FindAll("[data-testid=banda-error-buzon]").Should().BeEmpty("el personal tiene su propia unidad, como en el desplegable de buzones");
    }

    [Fact]
    public void Con_varios_buzones_en_error_hay_una_banda_por_buzon_por_orden_de_nombre_y_cada_accion_dice_cual()
    {
        this.ConRolDeEscritura(Roles.Administrador);
        var escenario = new Escenario();
        escenario.ConexionesBuzon.AddRange([BuzonEnError("Proyectos"), BuzonHabilitado("Administración"), BuzonEnError("Oficina Reus")]);

        var (cut, _) = Renderizar(escenario);

        TextosDeBandas(cut).Should().Equal("El buzón Oficina Reus no se está leyendo.", "El buzón Proyectos no se está leyendo.");
        cut.FindAll("[data-testid=reconectar-buzon-banda]").Select(b => b.GetAttribute("aria-label"))
            .Should().Equal("Reconectar el buzón Oficina Reus", "Reconectar el buzón Proyectos");
    }

    [Fact]
    public async Task El_Administrador_reconecta_el_buzon_con_ReactivarConexionCommand_y_la_banda_desaparece_al_volver_a_leer_el_estado()
    {
        this.ConRolDeEscritura(Roles.Administrador);
        var escenario = new Escenario();
        var buzon = BuzonEnError("Oficina Reus");
        escenario.ConexionesBuzon.Add(buzon);
        var reactivadas = new List<Guid>();
        escenario.Interceptar = p =>
        {
            if (p is not ReactivarConexionCommand c) return null;
            reactivadas.Add(c.ConexionId);
            escenario.ConexionesBuzon[escenario.ConexionesBuzon.IndexOf(buzon)] = BuzonHabilitado("Oficina Reus") with { Id = buzon.Id };
            return Task.FromResult<object?>(Result.Exito());
        };
        var (cut, _) = Renderizar(escenario);

        await cut.Find("[data-testid=reconectar-buzon-banda]").ClickAsync();

        cut.WaitForAssertion(() => cut.FindAll("[data-testid=banda-error-buzon]").Should().BeEmpty());
        reactivadas.Should().Equal(buzon.Id);
    }

    [Fact]
    public async Task Si_Reconectar_falla_la_banda_sigue_y_la_accion_vuelve_a_estar_disponible()
    {
        this.ConRolDeEscritura(Roles.Administrador);
        var escenario = new Escenario();
        escenario.ConexionesBuzon.Add(BuzonEnError("Oficina Reus"));
        var intentos = 0;
        escenario.Interceptar = p =>
        {
            if (p is not ReactivarConexionCommand) return null;
            intentos++;
            return Task.FromResult<object?>(Result.Fallo(Error.Crear("Conexion.NoReactivable", "Microsoft no reconoce el buzón.")));
        };
        var (cut, _) = Renderizar(escenario);

        await cut.Find("[data-testid=reconectar-buzon-banda]").ClickAsync();

        cut.WaitForAssertion(() => intentos.Should().Be(1));
        TextosDeBandas(cut).Should().Equal("El buzón Oficina Reus no se está leyendo.");
        cut.WaitForAssertion(() => cut.Find("[data-testid=reconectar-buzon-banda]").HasAttribute("disabled").Should().BeFalse());
    }

    [Fact]
    public async Task Al_reconectar_con_exito_se_avisa_con_el_nombre_del_buzon()
    {
        this.ConRolDeEscritura(Roles.Administrador);
        var escenario = new Escenario();
        escenario.ConexionesBuzon.Add(BuzonEnError("Oficina Reus"));
        escenario.Interceptar = p => p is ReactivarConexionCommand ? Task.FromResult<object?>(Result.Exito()) : null;
        var (cut, _) = Renderizar(escenario);

        await cut.Find("[data-testid=reconectar-buzon-banda]").ClickAsync();

        cut.WaitForAssertion(() => HayToast(this, "Buzón Oficina Reus reconectado.").Should().BeTrue());
    }

    [Fact]
    public async Task Si_el_comando_de_reconectar_lanza_una_excepcion_se_avisa_sin_texto_tecnico_y_la_accion_vuelve_a_estar_disponible()
    {
        this.ConRolDeEscritura(Roles.Administrador);
        var escenario = new Escenario();
        escenario.ConexionesBuzon.Add(BuzonEnError("Oficina Reus"));
        escenario.Interceptar = p => p is ReactivarConexionCommand
            ? Task.FromException<object?>(new InvalidOperationException("detalle interno del proveedor"))
            : null;
        var (cut, _) = Renderizar(escenario);

        await cut.Find("[data-testid=reconectar-buzon-banda]").ClickAsync();

        cut.WaitForAssertion(() => HayToast(this, "No pudimos reconectar el buzón. Inténtalo de nuevo.").Should().BeTrue());
        Services.GetRequiredService<ToastService>().Mensajes.Should().NotContain(m => m.Mensaje.Contains("detalle interno"));
        TextosDeBandas(cut).Should().Equal("El buzón Oficina Reus no se está leyendo.");
        cut.WaitForAssertion(() => cut.Find("[data-testid=reconectar-buzon-banda]").HasAttribute("disabled").Should().BeFalse());
    }

    [Fact]
    public async Task Mientras_un_buzon_se_reconecta_la_accion_queda_bloqueada_y_un_segundo_clic_no_reenvia_el_comando()
    {
        this.ConRolDeEscritura(Roles.Administrador);
        var escenario = new Escenario();
        escenario.ConexionesBuzon.Add(BuzonEnError("Oficina Reus"));
        var respuesta = new TaskCompletionSource<object?>();
        var envios = 0;
        escenario.Interceptar = p =>
        {
            if (p is not ReactivarConexionCommand) return null;
            envios++;
            return respuesta.Task;
        };
        var (cut, _) = Renderizar(escenario);

        var primerClic = cut.Find("[data-testid=reconectar-buzon-banda]").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Find("[data-testid=reconectar-buzon-banda]").HasAttribute("disabled").Should().BeTrue());
        await cut.Find("[data-testid=reconectar-buzon-banda]").ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(() => respuesta.SetResult(Result.Exito()));
        await primerClic;

        cut.WaitForAssertion(() => cut.Find("[data-testid=reconectar-buzon-banda]").HasAttribute("disabled").Should().BeFalse());
        envios.Should().Be(1);
    }

    [Fact]
    public async Task Si_la_pagina_se_retira_con_Reconectar_en_vuelo_al_volver_el_comando_no_falla_ni_vuelve_a_leer_el_estado()
    {
        this.ConRolDeEscritura(Roles.Administrador);
        var escenario = new Escenario();
        escenario.ConexionesBuzon.Add(BuzonEnError("Oficina Reus"));
        var respuesta = new TaskCompletionSource<object?>();
        escenario.Interceptar = p => p is ReactivarConexionCommand ? respuesta.Task : null;
        var (cut, mediador) = Renderizar(escenario);
        var lecturasAntes = mediador.Enviados.OfType<ObtenerConexionesIntegracionQuery>().Count();
        var clic = cut.Find("[data-testid=reconectar-buzon-banda]").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => mediador.Enviados.OfType<ReactivarConexionCommand>().Should().HaveCount(1));

        await CierreDePagina.CerrarPaginaAsync(cut, this);
        respuesta.SetResult(Result.Exito());
        var esperar = async () => await clic;

        await esperar.Should().NotThrowAsync("el ciclo de vida ya liberó el token de la página: no se vuelve a pedir");
        mediador.Enviados.OfType<ObtenerConexionesIntegracionQuery>().Count().Should().Be(lecturasAntes,
            "una página retirada no relee el estado de los buzones");
    }
    [Theory]
    [InlineData(Roles.GestorCae)]
    [InlineData(Roles.CoordinadorCae)]
    [InlineData(Roles.DireccionCae)]
    [InlineData(Roles.Consulta)]
    public void Quien_no_es_Administrador_ve_el_texto_de_la_banda_sin_la_accion(string rol)
    {
        this.ConRolDeEscritura(rol);
        var escenario = new Escenario();
        escenario.ConexionesBuzon.Add(BuzonEnError("Oficina Reus"));

        var (cut, _) = Renderizar(escenario);

        TextosDeBandas(cut).Should().Equal("El buzón Oficina Reus no se está leyendo.");
        cut.FindAll("[data-testid=reconectar-buzon-banda]").Should().BeEmpty();
        cut.Find("[data-testid=banda-error-buzon]").QuerySelectorAll("button").Should().BeEmpty();
    }

    [Fact]
    public void Si_no_se_pueden_leer_los_buzones_no_se_pinta_banda_y_la_lista_sigue()
    {
        this.ConRolDeEscritura(Roles.Administrador);
        var escenario = new Escenario();
        escenario.Conversaciones.Add(Conversacion("Documentación pendiente", ClienteRefrielectric));
        escenario.Interceptar = p => p is ObtenerConexionesIntegracionQuery
            ? Task.FromException<object?>(new InvalidOperationException("sin acceso"))
            : null;

        var (cut, _) = Renderizar(escenario);

        cut.FindAll("[data-testid=banda-error-buzon]").Should().BeEmpty("un fallo de lectura no es «ningún buzón en error», pero tampoco se inventa uno");
        AsuntosVisibles(cut).Should().Equal("Documentación pendiente");
    }

    [Fact]
    public async Task La_banda_se_lee_con_la_consulta_de_buzones_propios_y_generales_del_Tenant_activo()
    {
        this.ConRolDeEscritura(Roles.Administrador);

        var (_, mediador) = Renderizar(new Escenario());

        await Task.Yield();
        mediador.Enviados.OfType<ObtenerConexionesIntegracionQuery>().Should().OnlyContain(q => q.SoloPropiasYGenerales,
            "la banda no pide los buzones personales de otros Gestores CAE");
    }

    [Fact]
    public async Task En_la_vista_unificada_de_otra_Empresa_gestionada_la_banda_no_se_dibuja_y_al_volver_al_Tenant_activo_reaparece()
    {
        this.ConRolDeEscritura(Roles.Administrador);
        var escenario = new Escenario();
        escenario.ConexionesBuzon.Add(BuzonEnError("Oficina Reus"));
        var (cut, _) = RenderizarConEmpresas(escenario, Responde(ConjuntoDeEmpresas(EmpresaActiva, EmpresaOtra)));
        cut.WaitForElement(".eg-boton");
        cut.FindAll("[data-testid=banda-error-buzon]").Should().HaveCount(1);

        await ElegirAsync(cut, "Construcciones Ebro");

        cut.WaitForAssertion(() => cut.FindAll("[data-testid=banda-error-buzon]").Should().BeEmpty(
            "la banda habla del Tenant activo; los buzones de la lista de otra Empresa gestionada no se leen aquí"));

        await ElegirAsync(cut, "Talleres Norte");

        cut.WaitForAssertion(() => cut.FindAll("[data-testid=banda-error-buzon]").Should().HaveCount(1));
    }
}
