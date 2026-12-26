using System.Collections.Concurrent;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.BusquedaGlobal.Commands.RegistrarUsoReciente;
using CaeManager.Application.BusquedaGlobal.Queries.BuscarGlobal;
using CaeManager.Application.BusquedaGlobal.Queries.ContarVencenEstaSemana;
using CaeManager.Domain.Documentos;
using CaeManager.Application.BusquedaGlobal.Queries.ObtenerRecientes;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.AtajosGlobales;
using CaeManager.Web.Features.BusquedaGlobal;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// El palette global (Ctrl/Cmd+K, <see cref="BuscadorGlobal"/>) contra su
/// mockup Gen 2, y el contrato de comportamiento que el mockup no dibuja pero
/// el overlay tiene que cumplir igual.
///
/// <para><b>Lo que esto SÍ observa</b>: la estructura Gen 2 del panel
/// (cabecera con lupa y chip «esc», secciones con título, caja de icono,
/// pista «↵ …» solo en la fila activa, pie con ámbito y chuleta); la
/// semántica accesible del listado (<c>role="listbox"</c>/<c>option</c>,
/// <c>aria-selected</c> y <c>aria-activedescendant</c> siguiendo al índice);
/// la terminología canónica del subtítulo; la navegación con ↑↓ y Enter y el
/// cierre con Escape, disparados como eventos reales sobre el input; el salto
/// de grupo por su punto de entrada <c>[JSInvokable]</c>; y las cuatro
/// familias del contrato: concurrencia por generación, ausencia de arrastre
/// entre aperturas, guarda de reentrada y desenlaces honestos.</para>
///
/// <para><b>Lo que NO observa</b>: el CSS aislado (bUnit no lo aplica — las
/// clases aquí son solo selectores); la interceptación real de Ctrl/Cmd+K y
/// de Tab, que vive en <c>wwwroot/js/buscador-global.js</c> sobre
/// <c>document</c> y sobre el <c>&lt;input&gt;</c> y no existe bajo
/// <c>JSRuntimeMode.Loose</c> — estos tests entran por
/// <c>AbrirDesdeJs</c>/<c>SaltarGrupoDesdeJs</c>, que es la lógica C# que ese
/// JS invoca, no el atajo del navegador; el foco real del input (se pide por
/// interop, que aquí es un falso); el alcance de cartera y la autorización,
/// que son de Application y de PostgreSQL.</para>
/// </summary>
public class BuscadorGlobalGen2Tests : BunitContext
{
    public BuscadorGlobalGen2Tests() => JSInterop.Mode = JSRuntimeMode.Loose;

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    public async Task Un_reciente_externo_se_descarta_y_Enter_no_navega_a_el(string ruta)
    {
        var mediador = new MediadorControlado
        {
            Recientes = [new("Centro", null, "Reciente manipulado", null, ruta)]
        };
        var cut = await RenderizarYAbrir(mediador);
        cut.FindAll("a.buscador-item").Should().NotContain(a =>
            a.TextContent.Contains("Reciente manipulado", StringComparison.Ordinal) ||
            a.GetAttribute("href") == ruta);

        var navegacion = Services.GetRequiredService<NavigationManager>();
        var inicial = navegacion.Uri;
        await Input(cut).TeclaAsync("Enter");
        navegacion.Uri.Should().Be(inicial);
        mediador.Enviados.OfType<RegistrarUsoRecienteCommand>().Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    public async Task Un_resultado_externo_no_se_ofrece_ni_navega_ni_registra_uso(string ruta)
    {
        var mediador = new MediadorControlado
        {
            Resultado = new ResultadoBusquedaGlobalDto(
                [new ItemBusquedaDto(IdCliente, "Refrielectric S.A.", "Cliente", ruta)], [], [], [])
        };
        var cut = await RenderizarYAbrir(mediador, Roles.Consulta);
        await Input(cut).EscribirAsync("refri");

        Filas(cut).Should().BeEmpty();

        var navegacion = Services.GetRequiredService<NavigationManager>();
        var inicial = navegacion.Uri;
        await Input(cut).TeclaAsync("Enter");
        navegacion.Uri.Should().Be(inicial);
        mediador.Enviados.OfType<RegistrarUsoRecienteCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Guardar_filtro_actual_navega_a_una_ruta_local_con_la_consulta_y_la_accion()
    {
        var cut = Renderizar(new MediadorControlado());
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo("documentos?estado=vencido");
        await cut.InvokeAsync(() => cut.Instance.AbrirDesdeJs());

        var fila = cut.FindAll("a.buscador-item")
            .Single(a => a.QuerySelector(".buscador-item-titulo")!.TextContent.Trim() == "Guardar filtro actual");
        fila.GetAttribute("href").Should().Be("/documentos?estado=vencido&accion=guardar-filtro");

        await fila.ClickAsync(new MouseEventArgs());
        navegacion.Uri.Should().EndWith("/documentos?estado=vencido&accion=guardar-filtro");
    }

    [Theory]
    [InlineData("12345678A", "12345678Z")]
    [InlineData("X1234567A", "X1234567L")]
    public async Task Una_letra_incorrecta_muestra_correccion_y_no_consulta(string valor, string corregido)
    {
        var mediador = new MediadorControlado();
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync(valor);
        cut.Find("[role=status]").TextContent.Should().Be($"La letra no cuadra: ¿quisiste decir {corregido}?");
        mediador.Enviados.OfType<BuscarGlobalQuery>().Should().BeEmpty();
        cut.FindAll("a.buscador-item").Should().BeEmpty();
    }

    [Fact]
    public async Task Un_documento_sin_coincidencia_informa_de_la_cartera_sin_ofrecer_crear_nombres()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado());
        await Input(cut).EscribirAsync("12345678Z");
        cut.Find("[role=status]").TextContent.Should().Be("Ningún Trabajador de tu cartera con ese documento");
        cut.FindAll("a.buscador-item").Should().BeEmpty();
    }

    [Fact]
    public async Task Un_documento_coincidente_abre_la_ficha_sin_mostrar_el_dni()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado { Resultado = UnTrabajador });
        await Input(cut).EscribirAsync("12345678Z");
        cut.Find(".buscador-item-subtitulo").TextContent.Should().Contain("Coincide con el documento buscado");
        cut.Find(".buscador-item-subtitulo").TextContent.Should().NotContain("12345678Z");
        await cut.Find("a.buscador-item").ClickAsync(new MouseEventArgs());
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/trabajadores/{IdTrabajador}");
    }

    [Theory]
    [InlineData("B12345674", "Ninguna Empresa ni Cliente de tu cartera con ese CIF")]
    [InlineData("B12345671", "Ninguna Empresa ni Cliente de tu cartera con ese CIF")]
    public async Task Un_cif_sin_resultados_o_invalido_da_el_texto_de_sin_resultados_de_cif(string valor, string aviso)
    {
        var cut = await RenderizarYAbrir(new MediadorControlado());
        await Input(cut).EscribirAsync(valor);
        cut.Find("[role=status]").TextContent.Should().Be(aviso);
        cut.FindAll("a.buscador-item").Should().BeEmpty();
    }

    [Fact]
    public async Task El_resultado_por_cif_identifica_la_coincidencia()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado { Resultado = UnClienteEmpresarial });
        await Input(cut).EscribirAsync("B12345674");
        cut.Find(".buscador-item-subtitulo").TextContent.Should().Be("Coincide con el CIF buscado");
    }

    [Theory]
    [InlineData("reclamar", "/comunicaciones")]
    [InlineData("subir", "/documentos?accion=crear")]
    [InlineData("ir a documentos", "/documentos")]
    public async Task Los_verbos_ofrecen_destinos_reales(string termino, string destino)
    {
        var cut = await RenderizarYAbrir(new MediadorControlado());
        await Input(cut).EscribirAsync(termino);
        cut.FindAll("a.buscador-item").Should().Contain(a => a.GetAttribute("href") == destino);
        cut.Find("input").GetAttribute("placeholder").Should().Be("Nombre, DNI, NIE, CIF o acción (reclamar, subir, ir a…)");
    }

    [Theory]
    [InlineData(Roles.ControlAcceso, false, false)]
    [InlineData(Roles.Consulta, true, false)]
    [InlineData(Roles.GestorCae, true, true)]
    public async Task Las_altas_exigen_escritura_y_reclamar_admite_a_Consulta(
        string rol, bool gestion, bool escritura)
    {
        var cut = await RenderizarYAbrir(new MediadorControlado(), rol);

        await Input(cut).EscribirAsync("crear");
        Filas(cut).Any(f => f.Titulo == "Crear Cliente").Should().Be(escritura);
        Filas(cut).Any(f => f.Titulo == "Crear documento").Should().Be(escritura);
        await Input(cut).EscribirAsync("alta guiada");
        Filas(cut).Any(f => f.Titulo == "Alta guiada de Cliente").Should().Be(escritura);
        await Input(cut).EscribirAsync("reclamar");
        Filas(cut).Any(f => f.Titulo == "Reclamar…").Should().Be(gestion);
        await Input(cut).EscribirAsync("subir");
        Filas(cut).Any(f => f.Titulo == "Subir…").Should().Be(escritura);
        await Input(cut).EscribirAsync("zzzqqq");
        foreach (var tipo in new[] { "empresa", "centro", "trabajador" })
            Filas(cut).Any(f => f.Titulo == $"Crear {tipo} «zzzqqq»").Should().Be(escritura, $"alta de {tipo}");
    }

    [Theory]
    [InlineData(false, PapelActivo.Outbound, false)]
    [InlineData(true, PapelActivo.Outbound, true)]
    [InlineData(true, PapelActivo.Inbound, false)]
    public async Task Las_tres_reclamaciones_siguen_la_admision_de_Comunicaciones(bool activo, PapelActivo papel, bool admite)
    {
        Services.Configure<ComunicacionesOptions>(opciones => opciones.Activo = activo);
        Services.AddSingleton<ICurrentUserService>(new UsuarioConPapel(papel));
        var mediador = new MediadorControlado { Resultado = UnTrabajador, Recientes = RecientesConSujeto };
        var cut = await RenderizarYAbrir(mediador);
        var abreNucleo = papel == PapelActivo.Outbound;
        Filas(cut).Count.Should().Be(abreNucleo ? 3 : 0);
        await Input(cut).EscribirAsync("ir a centro");
        Filas(cut).Any(f => f.Titulo == "Ir a Centro Norte").Should().Be(abreNucleo);
        await Input(cut).EscribirAsync("subir");
        Filas(cut).Any(f => f.Titulo == "Subir documento para Juan Pérez").Should().Be(abreNucleo);
        await Input(cut).EscribirAsync("sub");
        Filas(cut).Any(f => f.Titulo == "Subir…").Should().Be(abreNucleo);

        await Input(cut).EscribirAsync("reclam");
        Filas(cut).Any(f => f.Titulo == "Reclamar…").Should().Be(admite);
        await Input(cut).EscribirAsync("reclamar a obras");
        Filas(cut).Any(f => f.Titulo == "Reclamar a Obras y Estructuras del Ebro S.L.").Should().Be(admite);
        mediador.Enviados.OfType<ContarVencenEstaSemanaDeEmpresaQuery>().Any().Should().Be(admite);
        await Input(cut).EscribirAsync("12345678Z");
        Filas(cut).Any(f => f.Titulo == "Juan Pérez").Should().Be(abreNucleo);
        Filas(cut).Any(f => f.Titulo == "Subir documento para Juan Pérez").Should().Be(abreNucleo);
        Filas(cut).Any(f => f.Titulo == "Reclamar a Montajes Ebro S.L.").Should().Be(admite);

        await Input(cut).EscribirAsync("crear");
        Filas(cut).Any(f => f.Titulo == "Crear documento").Should().Be(abreNucleo);
        Filas(cut).Any(f => f.Titulo == "Crear Cliente").Should().Be(papel == PapelActivo.Outbound);
        await Input(cut).EscribirAsync("alta guiada");
        Filas(cut).Any(f => f.Titulo == "Alta guiada de Cliente").Should().Be(papel == PapelActivo.Outbound);
    }

    [Fact]
    public async Task Inbound_filtra_tambien_las_acciones_de_pantalla_los_resultados_y_los_enlaces_fuera_de_la_lista()
    {
        Services.AddSingleton<ICurrentUserService>(new UsuarioConPapel(PapelActivo.Inbound));
        var mediador = new MediadorControlado
        {
            Resultado = DosEntidades with { HayMasTrabajadores = true },
            Recientes = [new("Accion", null, "Exportar", null, "/documentos/exportar.xlsx"),
                new("Accion", null, "Mi avatar", null, "/mi-avatar")],
        };
        var cut = Renderizar(mediador);
        await cut.InvokeAsync(() => Services.GetRequiredService<NavigationManager>().NavigateTo("/documentos"));
        await cut.InvokeAsync(cut.Instance.AbrirDesdeJs);
        Filas(cut).Select(f => f.Href).Should().Equal("/mi-avatar");

        foreach (var termino in new[] { "refri", "B12345674", "12345678Z" })
        {
            await Input(cut).EscribirAsync(termino);
            Filas(cut).Should().BeEmpty();
            cut.FindAll("a.buscador-ver-mas, a.buscador-vacio-enlace").Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Consulta_conserva_las_lecturas_pero_no_las_escrituras_guardadas_como_recientes()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado
        {
            Recientes = [
                new("Accion", null, "Alta", null, "/documentos?accion=crear"),
                new("Accion", null, "Guiada", null, "/clientes/alta-guiada"),
                new("Accion", null, "Subir", null, $"/trabajadores/{IdTrabajador}?pestana=documentacion&accion=subir"),
                new("Accion", null, "Filtro", null, "/documentos?accion=guardar-filtro"),
                new("Centro", null, "Ruta antigua", null, "/inexistente"),
                new("Accion", null, "Exportar", null, "/centros/exportar.xlsx")],
        }, Roles.Consulta);
        Filas(cut).Select(f => f.Titulo).Should().Equal("Filtro", "Exportar");
    }

    [Fact]
    public async Task El_CIF_abre_la_ficha_de_Cliente_empresarial_aunque_el_rol_no_pueda_abrir_la_lista()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado
        {
            Resultado = DosEntidades with { ListadoVerMasEmpresas = "clientes", HayMasTrabajadores = true },
        }, Roles.ControlAcceso);
        await Input(cut).EscribirAsync("refri");
        Filas(cut).Select(f => f.Titulo).Should().Equal("Juan Pérez");
        cut.Find("a.buscador-ver-mas").GetAttribute("href").Should().Be("/trabajadores?q=refri");
        await Input(cut).EscribirAsync("B12345674");
        Filas(cut).Select(f => f.Href).Should().Equal($"/clientes/{IdCliente}");
    }

    [Fact]
    public async Task Un_fallo_de_papel_conserva_la_paleta_y_los_atajos_y_la_siguiente_consulta_no_lo_reutiliza()
    {
        var usuario = new UsuarioConPapel(PapelActivo.Inbound) { Fallo = new InvalidOperationException() };
        Services.AddSingleton<ICurrentUserService>(usuario);
        Services.AddLocalization();
        var cut = await RenderizarYAbrir(new MediadorControlado());
        await Input(cut).EscribirAsync("crear");
        Filas(cut).Should().Contain(f => f.Titulo == "Crear documento");
        await Input(cut).TeclaAsync("Escape");

        var atajos = Render<AtajosGlobales>();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        await atajos.InvokeAsync(() => atajos.Instance.IrA("t"));
        navegacion.Uri.Should().EndWith("/trabajadores");
        await atajos.InvokeAsync(atajos.Instance.AlternarAyuda);
        atajos.FindAll("kbd").Select(k => k.TextContent).Should().Contain("g t").And.Contain("n");
        await atajos.InvokeAsync(atajos.Instance.AlternarAyuda);
        usuario.Fallo = null;
        await atajos.InvokeAsync(atajos.Instance.CrearAqui);
        await atajos.InvokeAsync(() => atajos.Instance.IrA("d"));
        navegacion.Uri.Should().EndWith("/trabajadores");
        await atajos.InvokeAsync(atajos.Instance.AlternarAyuda);
        atajos.FindAll("kbd").Select(k => k.TextContent).Should().NotContain("g t").And.NotContain("n");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_cancelacion_de_la_lectura_del_papel_se_propaga(bool canceladoAntes)
    {
        using var fuente = new CancellationTokenSource();
        var usuario = new UsuarioConPapel(PapelActivo.Outbound);
        if (canceladoAntes) fuente.Cancel();
        else usuario.Fallo = new OperationCanceledException();
        Services.AddSingleton<ICurrentUserService>(usuario);
        this.ConRolDeEscritura();
        var estado = Services.GetRequiredService<AuthenticationStateProvider>().GetAuthenticationStateAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AdmisionDeDestinos.ContextoAsync(estado, Services, false, fuente.Token));
    }

    private sealed class UsuarioConPapel(PapelActivo papel) : ICurrentUserService
    {
        public Exception? Fallo { get; set; }
        public Task<PapelActivo> ObtenerPapelActivoAsync() =>
            Fallo is { } fallo ? Task.FromException<PapelActivo>(fallo) : Task.FromResult(papel);
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(null);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(Roles.GestorCae);
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(null);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    [Fact]
    public async Task Control_de_acceso_tampoco_recibe_reclamaciones_con_sujeto()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado { Resultado = UnTrabajador, Recientes = RecientesConSujeto }, Roles.ControlAcceso);
        await Input(cut).EscribirAsync("reclamar");
        Filas(cut).Should().NotContain(f => f.Href == "/comunicaciones");
        await Input(cut).EscribirAsync("12345678Z");
        Filas(cut).Should().Contain(f => f.Titulo == "Juan Pérez").And.NotContain(f => f.Href == "/comunicaciones");
    }

    // ---------------------------------------------------------------------
    // Búsqueda por documento y acciones con sujeto (maqueta Command Palette)
    // ---------------------------------------------------------------------

    private static readonly ResultadoBusquedaGlobalDto UnTrabajadorSinEmpresa = new(
        [], [],
        [new ItemBusquedaDto(IdTrabajador, "Juan Pérez", null, "/trabajadores/22222222-2222-2222-2222-222222222222")],
        []);

    private static IReadOnlyList<string> TitulosDeGrupo(IRenderedComponent<BuscadorGlobal> cut) =>
        cut.FindAll(".buscador-grupo-titulo").Select(t => t.TextContent.Trim()).ToList();

    private static IReadOnlyList<(string Titulo, string Subtitulo, string? Href)> Filas(IRenderedComponent<BuscadorGlobal> cut) =>
        cut.FindAll("a.buscador-item").Select(a => (
            a.QuerySelector(".buscador-item-titulo")!.TextContent.Trim(),
            a.QuerySelector(".buscador-item-subtitulo")?.TextContent.Trim() ?? string.Empty,
            a.GetAttribute("href"))).ToList();

    [Fact]
    public async Task Un_dni_con_coincidencia_ofrece_trabajador_y_acciones_con_sujeto()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado { Resultado = UnTrabajador });
        await Input(cut).EscribirAsync("12345678Z");

        TitulosDeGrupo(cut).Should().Equal("Trabajador", "Acciones");
        Filas(cut).Should().Equal(
            ("Juan Pérez", "Coincide con el documento buscado · Montajes Ebro S.L.", $"/trabajadores/{IdTrabajador}"),
            ("Subir documento para Juan Pérez", "Abre la subida con el Trabajador fijado", $"/trabajadores/{IdTrabajador}?pestana=documentacion&accion=subir"),
            ("Reclamar a Montajes Ebro S.L.", "Lo que le falta a Juan Pérez", "/comunicaciones"));
        cut.Markup.Should().NotContain("12345678", "el documento buscado nunca se proyecta en la paleta");
    }

    [Theory]
    [InlineData(0, "Abrir Trabajador 360")]
    [InlineData(1, "Subir")]
    [InlineData(2, "Reclamar")]
    public async Task Las_filas_de_la_busqueda_por_dni_dicen_su_verbo_en_la_pista(int fila, string pista)
    {
        var cut = await RenderizarYAbrir(new MediadorControlado { Resultado = UnTrabajador });
        await Input(cut).EscribirAsync("12345678Z");
        // La primera fila ya está activa al escribir: hacen falta «fila» pulsaciones, no una más.
        for (var i = 0; i < fila; i++) await Input(cut).TeclaAsync("ArrowDown");

        cut.Find(".buscador-item-pista").TextContent.Trim().Should().Be($"↵ {pista}");
    }

    [Fact]
    public async Task Un_nie_con_coincidencia_usa_el_mismo_esquema_que_un_dni()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado { Resultado = UnTrabajador });
        await Input(cut).EscribirAsync("X1234567L");

        TitulosDeGrupo(cut).Should().Equal("Trabajador", "Acciones");
    }

    [Fact]
    public async Task Sin_organizacion_empleadora_no_se_ofrece_reclamar()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado { Resultado = UnTrabajadorSinEmpresa });
        await Input(cut).EscribirAsync("12345678Z");

        Filas(cut).Select(f => f.Titulo).Should().Equal("Juan Pérez", "Subir documento para Juan Pérez");
    }

    [Fact]
    public async Task Un_cif_con_coincidencia_ofrece_el_grupo_Empresa_con_su_ficha()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado { Resultado = UnClienteEmpresarial });
        await Input(cut).EscribirAsync("B12345674");

        TitulosDeGrupo(cut).Should().Equal("Empresa");
        Filas(cut).Should().Equal(("Refrielectric S.A.", "Coincide con el CIF buscado", $"/clientes/{IdCliente}"));
        await Input(cut).TeclaAsync("ArrowDown");
        cut.Find(".buscador-item-pista").TextContent.Trim().Should().Be("↵ Abrir Empresa 360");
        cut.Markup.Should().NotContain("B12345674");
    }

    [Theory]
    [InlineData("Subcontrata", "/subcontratas/")]
    [InlineData(null, "/empresas/")]
    public async Task La_ficha_de_empresa_sigue_el_papel_que_trajo_la_fila(string? papel, string prefijo)
    {
        var id = Guid.Parse("55555555-5555-5555-5555-555555555555");
        var cut = await RenderizarYAbrir(new MediadorControlado
        {
            Resultado = new ResultadoBusquedaGlobalDto([new ItemBusquedaDto(id, "Andamios Delta S.L.", papel, "/listado?q=x")], [], [], [])
        });
        await Input(cut).EscribirAsync("B12345674");

        Filas(cut).Single().Href.Should().Be($"{prefijo}{id}");
    }

    [Fact]
    public async Task Un_dni_valido_sin_coincidencia_no_ofrece_acciones_ni_crear()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado());
        await Input(cut).EscribirAsync("12345678Z");

        cut.FindAll(".buscador-grupo").Should().BeEmpty();
        cut.Find("[role=status]").TextContent.Should().Be("Ningún Trabajador de tu cartera con ese documento");
    }

    [Theory]
    [InlineData(EstadoDocumento.Vencido, 2, false, "2 documentos vencidos")]
    [InlineData(EstadoDocumento.Vencido, 1, false, "1 documento vencido")]
    [InlineData(EstadoDocumento.Vigente, 0, false, "Al día")]
    [InlineData(EstadoDocumento.SinCaducidad, 0, false, "Al día")]
    [InlineData(EstadoDocumento.Vigente, 0, true, "Pendiente")]
    [InlineData(EstadoDocumento.Urgente, 0, false, "Por vencer")]
    public async Task Un_dni_coincidente_muestra_el_estado_del_trabajador_como_la_maqueta(
        EstadoDocumento peor, int vencidos, bool faltantes, string esperado)
    {
        var conEstado = UnTrabajador with
        {
            Trabajadores = [UnTrabajador.Trabajadores[0] with { EstadoTrabajador = new(peor, vencidos, faltantes) }]
        };
        var cut = await RenderizarYAbrir(new MediadorControlado { Resultado = conEstado });
        await Input(cut).EscribirAsync("12345678Z");

        Filas(cut)[0].Subtitulo.Should().Be($"Coincide con el documento buscado · Montajes Ebro S.L. · {esperado}");
    }

    [Fact]
    public async Task Sin_escritura_no_se_ofrece_subir_documento_para_el_trabajador()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado { Resultado = UnTrabajador, Recientes = RecientesConSujeto }, Roles.Consulta);
        await Input(cut).EscribirAsync("12345678Z");
        Filas(cut).Should().NotContain(f => f.Titulo.StartsWith("Subir documento para "));
        Filas(cut).Should().Contain(f => f.Titulo == "Reclamar a Montajes Ebro S.L.");

        await Input(cut).EscribirAsync("subir");
        Filas(cut).Should().NotContain(f => f.Titulo.StartsWith("Subir documento para "),
            "sin escritura el enlace no abriría la subida: no se ofrece");
    }

    [Fact]
    public async Task Reclamar_a_la_empresa_lleva_los_documentos_que_vencen_esta_semana()
    {
        var mediador = new MediadorControlado { Recientes = RecientesConSujeto, VencenEstaSemana = 6 };
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("reclamar");

        cut.WaitForAssertion(() => Filas(cut).Should().Contain(
            ("Reclamar a Obras y Estructuras del Ebro S.L.", "6 documentos vencen esta semana", "/comunicaciones")));
        mediador.Enviados.OfType<ContarVencenEstaSemanaDeEmpresaQuery>().Should().ContainSingle()
            .Which.EmpresaId.Should().Be(Guid.Parse("66666666-6666-6666-6666-666666666666"));

        await Input(cut).EscribirAsync("reclamar a obras");
        mediador.Enviados.OfType<ContarVencenEstaSemanaDeEmpresaQuery>().Should().ContainSingle(
            "el recuento es por sujeto y apertura, no por tecla");
    }

    /// <summary>
    /// El recuento «vencen esta semana» lleva el mismo tope que la búsqueda, pero su fallo degrada igual que antes: la
    /// acción va sin subtítulo y no se tumba un resultado que ya llegó bien ni se pinta el error de búsqueda.
    /// </summary>
    [Fact]
    public async Task Un_recuento_que_no_vuelve_deja_la_accion_sin_subtitulo_y_sin_error()
    {
        var mediador = new MediadorControlado { Recientes = RecientesConSujeto };
        var cut = await RenderizarYAbrir(mediador, tiempoMaximoBusqueda: TimeSpan.FromSeconds(2));
        _ = mediador.Retener(r => r is ContarVencenEstaSemanaDeEmpresaQuery); // no vuelve y no mira el token

        var escritura = Input(cut).EscribirAsync("reclamar");
        (await Task.WhenAny(escritura, Task.Delay(TimeSpan.FromSeconds(8)))).Should().BeSameAs(escritura,
            "el recuento que no vuelve tiene que terminar por el tope de espera");
        await escritura;

        cut.FindAll(".buscador-mensaje-error").Should().BeEmpty("el recuento no es la búsqueda: su tope no pinta el error");
        cut.Markup.Should().NotContain("Buscando…");
        Filas(cut).Should().Contain(("Reclamar a Obras y Estructuras del Ebro S.L.", string.Empty, "/comunicaciones"));

        // Se cancela solo el recuento: si siguiera vivo, la siguiente búsqueda esperaría a una consulta que nadie quiere.
        var indice = mediador.Enviados.ToList().FindIndex(e => e is ContarVencenEstaSemanaDeEmpresaQuery);
        mediador.TokensRecibidos.ElementAt(indice).IsCancellationRequested.Should().BeTrue(
            "al vencer el tope del recuento se cancela esa consulta, igual que la de la búsqueda");
    }

    [Fact]
    public async Task Sin_recuento_la_accion_de_reclamar_va_sin_subtitulo()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado { Recientes = RecientesConSujeto, VencenEstaSemana = null });
        await Input(cut).EscribirAsync("reclamar");

        Filas(cut).Should().Contain(("Reclamar a Obras y Estructuras del Ebro S.L.", string.Empty, "/comunicaciones"),
            "null es «no calculado» (fuera de cartera): no se inventa un 0");
    }

    [Fact]
    public async Task Ver_mas_lleva_al_listado_filtrado_del_modulo_que_se_quedo_corto()
    {
        var conMas = UnTrabajador with { HayMasTrabajadores = true };
        var cut = await RenderizarYAbrir(new MediadorControlado { Resultado = conMas });
        await Input(cut).EscribirAsync("juan");

        var verMas = cut.Find(".buscador-grupo a.buscador-ver-mas");
        verMas.TextContent.Should().Be("Ver más →");
        verMas.GetAttribute("href").Should().Be("/trabajadores?q=juan");
    }

    [Fact]
    public async Task Sin_categoria_corta_no_hay_ver_mas()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado { Resultado = UnTrabajador });
        await Input(cut).EscribirAsync("juan");
        cut.FindAll("a.buscador-ver-mas").Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_resultados_ofrece_buscar_en_documentos_por_identificador()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado());
        await Input(cut).EscribirAsync("12345678Z");

        var vacio = cut.Find(".buscador-vacio");
        vacio.QuerySelector(".buscador-vacio-texto")!.TextContent.Should().Be("Ningún Trabajador de tu cartera con ese documento");
        var enlace = vacio.QuerySelector("a.buscador-vacio-enlace")!;
        enlace.TextContent.Should().Be("Buscar en documentos por identificador →");
        enlace.GetAttribute("href").Should().Be("/documentos", "un DNI/NIE nunca viaja en la URL");
        cut.Markup.Should().NotContain("q=12345678Z");
    }

    [Fact]
    public async Task Sin_resultados_por_cif_lleva_el_cif_al_filtro_de_documentos()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado());
        await Input(cut).EscribirAsync("B12345674");

        cut.Find("a.buscador-vacio-enlace").GetAttribute("href").Should().Be("/documentos?q=B12345674",
            "un CIF no es un dato personal: el filtro sí lo lleva");
    }

    [Theory]
    [InlineData("clientes")]
    [InlineData("subcontratas")]
    [InlineData("empresas")]
    public async Task Ver_mas_de_empresas_va_al_listado_que_decidio_la_consulta(string listado)
    {
        var conMas = UnTrabajador with { ListadoVerMasEmpresas = listado };
        var cut = await RenderizarYAbrir(new MediadorControlado { Resultado = conMas });
        await Input(cut).EscribirAsync("ebro");

        cut.Find("a.buscador-ver-mas").GetAttribute("href").Should().Be($"/{listado}?q=ebro");
    }

    [Fact]
    public async Task El_chip_esc_es_un_boton_cerrar()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado());
        var esc = cut.Find("button.buscador-tecla-escape");
        esc.GetAttribute("aria-label").Should().Be("Cerrar");
        await esc.ClickAsync();
        cut.FindAll(".buscador-panel").Should().BeEmpty();
    }

    [Fact]
    public async Task El_pie_dice_buscando_en_con_dos_puntos()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado());
        cut.Find(".buscador-ambito").TextContent.Should().StartWith("Buscando en: ");
        cut.FindAll(".buscador-leyenda kbd").Select(k => k.TextContent).Should().Equal("↑↓", "Tab", "↵", "esc");
    }

    private static ItemRecienteDto[] RecientesConSujeto =>
    [
        new("Empresa", Guid.Parse("66666666-6666-6666-6666-666666666666"), "Obras y Estructuras del Ebro S.L.", "Subcontrata", "/subcontratas/66666666-6666-6666-6666-666666666666"),
        new("Trabajador", IdTrabajador, "Juan Pérez", "Obras y Estructuras del Ebro S.L.", $"/trabajadores/{IdTrabajador}"),
        new("Centro", Guid.Parse("33333333-3333-3333-3333-333333333333"), "Centro Norte", "Centro", "/centros/33333333-3333-3333-3333-333333333333"),
    ];

    [Theory]
    [InlineData("reclamar")]
    [InlineData("subir")]
    [InlineData("ir a")]
    public async Task Los_verbos_ofrecen_acciones_con_sujeto_de_los_recientes(string verbo)
    {
        var cut = await RenderizarYAbrir(new MediadorControlado { Recientes = RecientesConSujeto });
        await Input(cut).EscribirAsync(verbo);

        var filas = Filas(cut).Where(f => f.Titulo.StartsWith("Reclamar a ") || f.Titulo.StartsWith("Subir documento para ") || f.Titulo == "Ir a Centro Norte").ToList();
        filas.Should().Equal(
            ("Reclamar a Obras y Estructuras del Ebro S.L.", string.Empty, "/comunicaciones"),
            ("Subir documento para Juan Pérez", "Obras y Estructuras del Ebro S.L.", $"/trabajadores/{IdTrabajador}?pestana=documentacion&accion=subir"),
            ("Ir a Centro Norte", string.Empty, "/centros/33333333-3333-3333-3333-333333333333"));
        Filas(cut).Should().NotContain(f => f.Titulo == "Reclamar…" || f.Titulo == "Subir…",
            "la acción con sujeto sustituye a la genérica");
    }

    [Fact]
    public async Task Lo_escrito_tras_el_verbo_acota_el_sujeto_y_no_ofrece_crear()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado { Recientes = RecientesConSujeto, Resultado = SinNada });
        await Input(cut).EscribirAsync("subir para juan");

        Filas(cut).Select(f => f.Titulo).Should().Equal("Subir documento para Juan Pérez");
    }

    [Fact]
    public async Task Las_pistas_de_las_acciones_con_sujeto_son_Reclamar_Subir_y_Abrir()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado { Recientes = RecientesConSujeto });
        await Input(cut).EscribirAsync("reclamar");
        var pistas = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            pistas.Add(cut.Find(".buscador-item-pista").TextContent.Trim());
            await Input(cut).TeclaAsync("ArrowDown");
        }

        pistas.Should().Equal("↵ Reclamar", "↵ Subir", "↵ Abrir");
    }

    [Fact]
    public async Task Sin_recientes_los_verbos_se_quedan_en_la_accion_generica()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado());
        await Input(cut).EscribirAsync("reclamar");

        Filas(cut).Should().Contain(f => f.Titulo == "Reclamar…" && f.Href == "/comunicaciones");
    }

    [Theory]
    [InlineData("https://ajeno.example/centros/1")]
    [InlineData("/\t/evil.example")]
    [InlineData("/\n/evil.example")]
    [InlineData("/\r\n/evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("\\evil.example")]
    [InlineData("//evil.example")]
    public async Task Un_reciente_con_ruta_no_local_no_ofrece_ir_a(string ruta)
    {
        var cut = await RenderizarYAbrir(new MediadorControlado
        {
            Recientes = [new("Centro", null, "Centro Norte", "Centro", ruta)]
        });
        await Input(cut).EscribirAsync("ir a");

        Filas(cut).Should().NotContain(f => f.Titulo == "Ir a Centro Norte");
    }

    private static readonly Guid IdCliente = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid IdTrabajador = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static readonly ResultadoBusquedaGlobalDto SinNada = new([], [], [], []);

    /// <summary>
    /// El subtítulo "Cliente" es el micro-formato en bruto (un solo papel,
    /// sin coma) que produce BuscarGlobalQueryHandler para una Empresa con
    /// papel de Cliente empresarial — Empresa es una única categoría desde
    /// P41d (2026-09-18). La URL de destino sigue siendo /clientes?q=…
    /// para este papel (hallazgo de Codex, 2026-09-18): /empresas filtra por
    /// <c>ObtenerEmpresaIdsVisiblesAsync</c>, que para un Gestor CAE deriva de
    /// las contratistas de su cartera y puede NO incluir a sus propios
    /// Clientes — enviar ahí un Cliente visible solo por
    /// <c>ObtenerClienteIdsVisiblesAsync</c> aterrizaría en un listado vacío.
    /// </summary>
    private static readonly ResultadoBusquedaGlobalDto UnClienteEmpresarial = new(
        [new ItemBusquedaDto(IdCliente, "Refrielectric S.A.", "Cliente", "/clientes?q=Refrielectric")],
        [], [], []);

    /// <summary>
    /// Para Trabajador el handler pone en el subtítulo la razón social de la organización
    /// empleadora, no el tipo — y nunca el DNI (decisión del 2026-09-24).
    /// </summary>
    private static readonly ResultadoBusquedaGlobalDto UnTrabajador = new(
        [], [],
        [new ItemBusquedaDto(IdTrabajador, "Juan Pérez", "Montajes Ebro S.L.", "/trabajadores/22222222-2222-2222-2222-222222222222")],
        []);

    private static readonly ResultadoBusquedaGlobalDto DosEntidades = new(
        [new ItemBusquedaDto(IdCliente, "Refrielectric S.A.", "Cliente", "/clientes?q=Refrielectric")],
        [],
        [new ItemBusquedaDto(IdTrabajador, "Juan Pérez", "Montajes Ebro S.L.", "/trabajadores/22222222-2222-2222-2222-222222222222")],
        []);

    /// <summary>
    /// Mediador escrito a mano (no Moq) que además de responder registra lo
    /// enviado y los tokens recibidos, y permite retener una petición para
    /// resolverla fuera de orden. Deliberadamente <b>ignora</b> el
    /// CancellationToken: así los tests de concurrencia miden la guarda de
    /// generación del componente y no la cancelación — que es una petición,
    /// no una garantía, y un handler real puede no atenderla.
    /// </summary>
    private sealed class MediadorControlado : IMediator
    {
        private readonly List<(Func<object, bool> Criterio, TaskCompletionSource<object> Fuente)> _retenciones = [];

        // Cola concurrente, no List<T>: el debounce reanuda en el hilo del
        // renderer (SynchronizationContext de Blazor) mientras EsperarA lo
        // sondea desde el hilo de continuación del test — dos hilos reales.
        // Con List<T> eso lanzaba "Collection was modified" de forma
        // intermitente (~1/400 runs de CI, medido en REC-215).
        public ConcurrentQueue<object> Enviados { get; } = [];
        public ConcurrentQueue<CancellationToken> TokensRecibidos { get; } = [];
        public ResultadoBusquedaGlobalDto Resultado { get; set; } = SinNada;
        public IReadOnlyList<ItemRecienteDto> Recientes { get; set; } = [];
        public IReadOnlyList<ClienteAutorizadoDto> Autorizados { get; set; } = [];
        public int? VencenEstaSemana { get; set; }
        public Exception? FalloDeBusqueda { get; set; }
        public CaeManager.Domain.Common.Result ResultadoDeRegistro { get; set; } = CaeManager.Domain.Common.Result.Exito();

        public TaskCompletionSource<object> Retener(Func<object, bool> criterio)
        {
            var fuente = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            _retenciones.Add((criterio, fuente));
            return fuente;
        }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Enqueue(request!);
            TokensRecibidos.Enqueue(cancellationToken);

            var retencion = _retenciones.FirstOrDefault(r => r.Criterio(request!));
            if (retencion.Fuente is not null)
            {
                _retenciones.Remove(retencion);
                return (TResponse)await retencion.Fuente.Task;
            }

            if (request is BuscarGlobalQuery && FalloDeBusqueda is not null)
                throw FalloDeBusqueda;

            return (TResponse)(request switch
            {
                ObtenerRecientesQuery => (object)Recientes,
                ObtenerClientesAutorizadosQuery => Autorizados,
                BuscarGlobalQuery => Resultado,
                ContarVencenEstaSemanaDeEmpresaQuery => VencenEstaSemana,
                RegistrarUsoRecienteCommand => ResultadoDeRegistro,
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.")
            })!;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
        {
            Enviados.Enqueue(request!);
            TokensRecibidos.Enqueue(cancellationToken);
            return Task.CompletedTask;
        }

        public Task<object?> Send(object request, CancellationToken cancellationToken = default)
        {
            Enviados.Enqueue(request);
            return Task.FromResult<object?>(null);
        }

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private IRenderedComponent<BuscadorGlobal> Renderizar(MediadorControlado mediador, string rol = Roles.GestorCae, TimeSpan? tiempoMaximoBusqueda = null)
    {
        // «Subir documento para…» solo se ofrece con escritura (SoloConEscritura): por defecto, un rol que escribe.
        this.ConRolDeEscritura(rol);
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<BusquedaGlobalService>();
        Services.AddScoped<CaeManager.Application.Common.ITenantActual, TenantActualDePaletaFalso>();
        return Render<BuscadorGlobal>(p =>
        {
            if (tiempoMaximoBusqueda is { } tope) p.Add(c => c.TiempoMaximoBusqueda, tope);
        });
    }

    private async Task<IRenderedComponent<BuscadorGlobal>> RenderizarYAbrir(MediadorControlado mediador, string rol = Roles.GestorCae, TimeSpan? tiempoMaximoBusqueda = null)
    {
        var cut = Renderizar(mediador, rol, tiempoMaximoBusqueda);
        await cut.InvokeAsync(() => cut.Instance.AbrirDesdeJs());
        return cut;
    }

    private static Teclado Input(IRenderedComponent<BuscadorGlobal> cut) => new(cut);

    /// <summary>El sangrado del .razor mete saltos de línea dentro del texto; la frase es lo que se lee, no su maquetación.</summary>
    private static string SinEspaciosDeMas(string texto) =>
        string.Join(' ', texto.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// Espera a que el mediador registre una petición. No sirve
    /// <c>WaitForState</c> de bUnit: reevalúa su predicado en cada render del
    /// componente, y aquí lo que cambia es el estado del falso —una llamada
    /// que ocurre después del debounce, sin render de por medio—, así que
    /// expiraba sin llegar a comprobarlo nunca.
    /// </summary>
    private static async Task EsperarA(Func<bool> condicion, string queSeEsperaba)
    {
        var limite = DateTime.UtcNow.AddSeconds(10);
        while (!condicion() && DateTime.UtcNow < limite)
            await Task.Delay(10);

        condicion().Should().BeTrue($"el arnés esperaba {queSeEsperaba} y no llegó a ocurrir");
    }

    /// <summary>Azúcar mínimo para no repetir el selector del input en cada test.</summary>
    private sealed class Teclado(IRenderedComponent<BuscadorGlobal> cut)
    {
        public Task EscribirAsync(string texto) => cut.Find("input.buscador-input").InputAsync(texto);

        public Task TeclaAsync(string tecla) =>
            cut.Find("input.buscador-input").KeyDownAsync(new KeyboardEventArgs { Key = tecla });
    }

    // ---------------------------------------------------------------------
    // Validación del instrumento
    // ---------------------------------------------------------------------

    /// <summary>
    /// Control del arnés antes de afirmar nada sobre teclado: si bUnit no
    /// entregase el KeyDown al <c>@onkeydown</c> del componente, todos los
    /// tests de navegación de abajo serían verdes vacíos. Aquí la tecla tiene
    /// que producir un cambio observable (la fila activa pasa de la primera a la segunda).
    /// </summary>
    [Fact]
    public async Task El_arnes_entrega_la_pulsacion_al_componente_control_del_instrumento()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("refri");

        cut.FindAll("[aria-selected=true]").Should().ContainSingle()
            .Which.Id.Should().Be("buscador-item-0", "al escribir, la primera fila queda activa (maqueta: focus 0)");

        await Input(cut).TeclaAsync("ArrowDown");

        cut.FindAll("[aria-selected=true]").Should().ContainSingle().Which.Id.Should().Be("buscador-item-1",
            "si esto no cambia, bUnit no está entregando el KeyDown y ningún test de teclado de esta clase observa lo que dice observar");
    }

    /// <summary>
    /// Ronda 2 de la revisión visual, estado inicial: «En esta pantalla» lleva un icono distinto por acción
    /// (crear, guardar el filtro, exportar) y de subtítulo la pantalla («Documentos»), y la primera fila está activa.
    /// </summary>
    [Fact]
    public async Task En_esta_pantalla_cada_accion_lleva_su_icono_y_la_pantalla_de_subtitulo()
    {
        var cut = Renderizar(new MediadorControlado());
        Services.GetRequiredService<NavigationManager>().NavigateTo("documentos");
        await cut.InvokeAsync(() => cut.Instance.AbrirDesdeJs());

        var grupo = cut.FindAll(".buscador-grupo").Single(g => g.GetAttribute("aria-label") == "En esta pantalla");
        var filas = grupo.QuerySelectorAll("a.buscador-item").ToList();
        filas.Select(f => f.QuerySelector(".buscador-item-titulo")!.TextContent.Trim()).Should()
            .Equal("Nuevo documento", "Exportar a Excel", "Guardar filtro actual");
        filas.Select(f => f.QuerySelector(".buscador-item-subtitulo")?.TextContent.Trim()).Should().OnlyContain(s => s == "Documentos");
        filas.Select(f => f.QuerySelector(".buscador-item-icono svg")!.InnerHtml).Distinct().Should()
            .HaveCount(3, "pulso, descargar y filtro: un glifo por acción, no el mismo lápiz en las tres");

        cut.FindAll("[aria-selected=true]").Should().ContainSingle().Which.Id.Should().Be("buscador-item-0");
    }

    /// <summary>
    /// Ronda 2 de la revisión visual: tras una búsqueda la primera fila se pinta activa —fondo, borde
    /// izquierdo y la pista «↵ …»—, como <c>focus: 0</c> de la maqueta al escribir.
    /// </summary>
    [Fact]
    public async Task Tras_buscar_la_primera_fila_esta_activa_con_su_pista()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("refri");

        var primera = cut.FindAll("a.buscador-item")[0];
        primera.ClassList.Should().Contain("buscador-item-seleccionado");
        primera.QuerySelector(".buscador-item-pista").Should().NotBeNull("la fila activa lleva la pista de Enter");
        cut.FindAll(".buscador-item-pista").Should().ContainSingle();
    }

    /// <summary>
    /// Con la primera fila activa desde que se escribe, Enter no puede ejecutar una fila que no se ve:
    /// mientras la búsqueda está en vuelo la lista se sustituye por «Buscando…».
    /// </summary>
    [Fact]
    public async Task Enter_mientras_se_busca_no_ejecuta_ninguna_fila_oculta()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var retenida = mediador.Retener(r => r is BuscarGlobalQuery);
        var cut = await RenderizarYAbrir(mediador);
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var antes = navegacion.Uri;

        var escritura = Input(cut).EscribirAsync("refri");
        await EsperarA(() => mediador.Enviados.OfType<BuscarGlobalQuery>().Any(), "que la búsqueda quedase en vuelo");
        cut.Markup.Should().Contain("Buscando");

        cut.Find("input.buscador-input").HasAttribute("aria-activedescendant")
            .Should().BeFalse("con la lista oculta el input no apunta a ninguna fila");
        await Input(cut).TeclaAsync("Enter");

        navegacion.Uri.Should().Be(antes, "Enter no ejecuta lo que no se ve");
        await cut.InvokeAsync(() => retenida.TrySetResult(UnClienteEmpresarial));
        await escritura;
    }

    // ---------------------------------------------------------------------
    // Mockup Gen 2
    // ---------------------------------------------------------------------

    [Fact]
    public async Task La_cabecera_lleva_la_lupa_y_el_chip_de_escape()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado());

        var cabecera = cut.Find(".buscador-cabecera");
        cabecera.QuerySelector("svg").Should().NotBeNull("el mockup abre la fila con el icono de búsqueda");
        cabecera.QuerySelector(".buscador-tecla-escape")!.TextContent.Trim().Should().Be("esc");
    }

    [Fact]
    public async Task El_pie_declara_el_ambito_de_busqueda_y_la_chuleta_de_teclas()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado());

        // D-14: el ámbito es el de la empresa gestionada activa, no «tu cartera» (la búsqueda no cruza Tenants).
        cut.Find(".buscador-ambito").TextContent.Should().Contain("Buscando en").And.NotContain("tu cartera");
        cut.Find(".buscador-leyenda").TextContent.Should().Contain("navegar").And.Contain("grupo").And.Contain("cerrar");
    }

    [Fact]
    public async Task Las_entidades_se_agrupan_bajo_un_titulo_de_seccion()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var cut = await RenderizarYAbrir(mediador);

        await Input(cut).EscribirAsync("refri");

        cut.FindAll(".buscador-grupo-titulo").Select(t => t.TextContent.Trim())
            .Should().Contain("Entidades");
    }

    /// <summary>
    /// El mockup pone el tipo en el subtítulo de cada fila. El contrato de
    /// lenguaje decide cuál: la contraparte de una Relación Empresarial es el
    /// <b>Cliente empresarial</b>, que en pantalla se rotula «Cliente» (decisión
    /// de rótulo del 2026-10-09) — el literal que llega del handler es "Cliente".
    /// </summary>
    [Fact]
    public async Task El_subtitulo_de_una_contraparte_dice_Cliente()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var cut = await RenderizarYAbrir(mediador);

        await Input(cut).EscribirAsync("refri");

        cut.Find(".buscador-item-subtitulo").TextContent.Trim().Should().Be("Cliente");
    }

    /// <summary>
    /// Control positivo de P41d (2026-09-18, decisión del propietario): una
    /// Empresa con más de un papel contextual (Cliente empresarial y
    /// Subcontrata) llega del handler como UNA fila con el micro-formato CSV
    /// "Cliente,Subcontrata" — nunca como filas separadas por papel. La capa
    /// Web traduce ese CSV a la etiqueta canónica combinada.
    /// </summary>
    [Fact]
    public async Task Una_empresa_con_varios_papeles_pinta_una_sola_fila_con_ambos_papeles()
    {
        var idEmpresa = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var mediador = new MediadorControlado
        {
            Resultado = new ResultadoBusquedaGlobalDto(
                [new ItemBusquedaDto(idEmpresa, "Doble Papel S.L.", "Cliente,Subcontrata", "/clientes?q=Doble+Papel")],
                [], [], [])
        };
        var cut = await RenderizarYAbrir(mediador);

        await Input(cut).EscribirAsync("doble");

        // El fixture no siembra Centro ni Trabajador, así que junto a la
        // Empresa aparecen además las acciones "Crear centro"/"Crear
        // trabajador" (huecos de categoría, ver <see cref="Acciones"/>) —
        // ninguna de las dos lleva subtítulo, así que no contamina el
        // recuento de filas CON subtítulo, que es lo que este test mide.
        cut.FindAll(".buscador-item-titulo").Count(t => t.TextContent.Contains("Doble Papel S.L.", StringComparison.Ordinal))
            .Should().Be(1, "una Empresa con varios papeles contextuales sigue siendo una sola fila del buscador");
        cut.Find(".buscador-item-subtitulo").TextContent.Trim().Should().Be("Cliente · Subcontrata");
    }

    /// <summary>
    /// Cuando el subtítulo del DTO aporta algo distinto del tipo (la organización empleadora
    /// del Trabajador), se concatena en vez de sustituirse — «Trabajador · Montajes Ebro S.L.»,
    /// como el mockup del Command Palette.
    /// </summary>
    [Fact]
    public async Task El_subtitulo_de_un_trabajador_compone_el_tipo_con_el_dato_del_dto()
    {
        var mediador = new MediadorControlado { Resultado = UnTrabajador };
        var cut = await RenderizarYAbrir(mediador);

        await Input(cut).EscribirAsync("juan");

        cut.Find(".buscador-item-subtitulo").TextContent.Trim().Should().Be("Trabajador · Montajes Ebro S.L.");
    }

    /// <summary>
    /// Lo que se guarda como reciente al abrir un Trabajador es el subtítulo del DTO tal cual
    /// (la organización empleadora), y es lo que «Recientes» volverá a pintar: si el handler
    /// volviese a emitir el DNI, acabaría persistido en <c>EventosRecientesUsuario</c>. La
    /// ausencia del DNI en el DTO la fija <c>BuscarGlobalSinDniTests</c> (integración).
    /// </summary>
    [Fact]
    public async Task Abrir_un_trabajador_registra_como_reciente_el_subtitulo_del_dto()
    {
        var mediador = new MediadorControlado { Resultado = UnTrabajador };
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("juan");

        await cut.InvokeAsync(() => cut.Find("a.buscador-item").ClickAsync());

        await EsperarA(() => mediador.Enviados.OfType<RegistrarUsoRecienteCommand>().Any(),
            "que el registro del reciente llegase al mediador");
        var registrado = mediador.Enviados.OfType<RegistrarUsoRecienteCommand>().Single();
        registrado.Tipo.Should().Be("Trabajador");
        registrado.Subtitulo.Should().Be("Montajes Ebro S.L.");
    }

    /// <summary>La pista «↵ …» del mockup aparece SOLO en la fila activa, y dice el verbo de esa fila.</summary>
    [Fact]
    public async Task La_pista_de_Enter_solo_aparece_en_la_fila_activa()
    {
        var mediador = new MediadorControlado { Resultado = DosEntidades };
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("refri");

        var pistas = cut.FindAll(".buscador-item-pista");
        pistas.Should().ContainSingle("la pista pertenece a la fila activa (la primera, al escribir), no a todas");
        pistas[0].TextContent.Should().Contain("abrir ficha");

        await Input(cut).TeclaAsync("ArrowDown");

        cut.FindAll(".buscador-item-pista").Should().ContainSingle("al moverse, la pista se va con la fila activa");
        cut.Find("#buscador-item-1 .buscador-item-pista").Should().NotBeNull();
    }

    [Fact]
    public async Task La_pista_de_un_destino_de_navegacion_dice_ir_no_abrir_ficha()
    {
        var mediador = new MediadorControlado { Resultado = SinNada };
        var cut = await RenderizarYAbrir(mediador);

        await Input(cut).EscribirAsync("veh");

        cut.Find(".buscador-item-pista").TextContent.Should().Contain("ir").And.NotContain("abrir ficha");
    }

    // ---------------------------------------------------------------------
    // Accesibilidad
    // ---------------------------------------------------------------------

    [Fact]
    public async Task El_listado_es_un_listbox_de_opciones_anunciables()
    {
        var mediador = new MediadorControlado { Resultado = DosEntidades };
        var cut = await RenderizarYAbrir(mediador);

        await Input(cut).EscribirAsync("refri");

        cut.Find("[role=listbox]").Should().NotBeNull();
        cut.FindAll("[role=option]").Should().HaveCountGreaterThanOrEqualTo(2);
        cut.FindAll("[role=option]").Should().OnlyContain(o => o.HasAttribute("aria-selected"));
    }

    /// <summary>
    /// El elemento activo tiene que ser <i>anunciable</i>, no solo estar
    /// pintado de otro color: el input apunta a su id y solo esa fila lleva
    /// aria-selected=true.
    /// </summary>
    [Fact]
    public async Task El_input_apunta_a_la_fila_activa_con_aria_activedescendant()
    {
        var mediador = new MediadorControlado { Resultado = DosEntidades };
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("refri");

        cut.Find("input.buscador-input").GetAttribute("aria-activedescendant")
            .Should().Be("buscador-item-0", "al escribir la primera fila queda activa y el input apunta a ella");

        await Input(cut).TeclaAsync("ArrowDown");

        var activa = cut.FindAll("[aria-selected=true]").Should().ContainSingle().Subject;
        cut.Find("input.buscador-input").GetAttribute("aria-activedescendant")
            .Should().Be(activa.Id, "un lector de pantalla anuncia la fila a la que apunta el input, no la que tiene otro fondo");
    }

    // ---------------------------------------------------------------------
    // Comportamiento de teclado conservado
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Enter_abre_la_fila_activa()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("refri");

        await Input(cut).TeclaAsync("Enter");

        Services.GetRequiredService<NavigationManager>().Uri
            .Should().EndWith("/clientes?q=Refrielectric", "la primera fila está activa en cuanto llega el resultado");
    }

    [Fact]
    public async Task Escape_cierra_el_palette()
    {
        var cut = await RenderizarYAbrir(new MediadorControlado());

        cut.FindAll(".buscador-panel").Should().ContainSingle();

        await Input(cut).TeclaAsync("Escape");

        cut.FindAll(".buscador-panel").Should().BeEmpty();
    }

    [Fact]
    public async Task ArrowUp_no_se_sale_por_arriba_de_la_lista()
    {
        var mediador = new MediadorControlado { Resultado = DosEntidades };
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("refri");

        await Input(cut).TeclaAsync("ArrowDown");
        await Input(cut).TeclaAsync("ArrowUp");
        await Input(cut).TeclaAsync("ArrowUp");

        cut.FindAll("[aria-selected=true]").Should().ContainSingle()
            .Which.Id.Should().Be("buscador-item-0");
    }

    /// <summary>
    /// Tab salta de grupo, no de fila. Entra por el mismo método
    /// <c>[JSInvokable]</c> que invoca <c>buscador-global.js</c>: la
    /// interceptación del Tab en el navegador no existe en bUnit.
    /// </summary>
    [Fact]
    public async Task Tab_salta_al_primer_elemento_del_grupo_siguiente()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("client");

        var titulos = cut.FindAll(".buscador-grupo-titulo").Select(t => t.TextContent.Trim()).ToList();
        titulos.Should().HaveCountGreaterThan(1, "este test necesita al menos dos grupos para que Tab tenga a dónde saltar");

        await cut.InvokeAsync(() => cut.Instance.SaltarGrupoDesdeJs(retroceder: false));
        var primerGrupo = cut.FindAll("[aria-selected=true]").Should().ContainSingle().Subject.Id;

        await cut.InvokeAsync(() => cut.Instance.SaltarGrupoDesdeJs(retroceder: false));
        var segundoGrupo = cut.FindAll("[aria-selected=true]").Should().ContainSingle().Subject.Id;

        segundoGrupo.Should().NotBe(primerGrupo, "Tab tiene que moverse a otro grupo, no quedarse donde estaba");
    }

    // ---------------------------------------------------------------------
    // Contrato 1 — concurrencia
    // ---------------------------------------------------------------------

    /// <summary>
    /// Una respuesta lenta de una búsqueda ya superada no puede pintarse
    /// sobre la vigente. El mediador falso ignora el token a propósito: sin
    /// la comprobación de generación posterior al await, el resultado viejo
    /// llegaría igual y sustituiría al nuevo.
    /// </summary>
    [Fact]
    public async Task Una_respuesta_lenta_superada_no_se_pinta_sobre_la_vigente()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var cut = await RenderizarYAbrir(mediador);

        var retenida = mediador.Retener(r => r is BuscarGlobalQuery q && q.Termino == "lenta");

        var primera = Input(cut).EscribirAsync("lenta");
        await EsperarA(() => mediador.Enviados.OfType<BuscarGlobalQuery>().Any(q => q.Termino == "lenta"), "que la búsqueda de «lenta» llegase al mediador");

        mediador.Resultado = UnTrabajador;
        await Input(cut).EscribirAsync("juan");

        cut.Find(".buscador-item-titulo").TextContent.Should().Contain("Juan Pérez");

        // Llega ahora la respuesta de la búsqueda superada.
        await cut.InvokeAsync(() => retenida.TrySetResult(UnClienteEmpresarial));
        await primera;

        cut.FindAll(".buscador-item-titulo").Select(t => t.TextContent).Should()
            .NotContain(t => t.Contains("Refrielectric", StringComparison.Ordinal),
                "la respuesta de «lenta» pertenece a una búsqueda superada y no puede sustituir a la de «juan»");
        cut.Find(".buscador-item-titulo").TextContent.Should().Contain("Juan Pérez");
    }

    /// <summary>
    /// El indicador de "operación en curso" solo lo apaga la operación
    /// vigente: si lo apagase cualquiera que termine, el final de una
    /// búsqueda superada dejaría a la que sigue en vuelo sin su "Buscando…".
    /// </summary>
    [Fact]
    public async Task El_final_de_una_busqueda_superada_no_apaga_el_indicador_de_la_vigente()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var cut = await RenderizarYAbrir(mediador);

        var primeraRetenida = mediador.Retener(r => r is BuscarGlobalQuery q && q.Termino == "lenta");
        var segundaRetenida = mediador.Retener(r => r is BuscarGlobalQuery q && q.Termino == "otra");

        var primera = Input(cut).EscribirAsync("lenta");
        await EsperarA(() => mediador.Enviados.OfType<BuscarGlobalQuery>().Any(q => q.Termino == "lenta"), "que la búsqueda de «lenta» llegase al mediador");

        var segunda = Input(cut).EscribirAsync("otra");
        await EsperarA(() => mediador.Enviados.OfType<BuscarGlobalQuery>().Any(q => q.Termino == "otra"), "que la búsqueda de «otra» llegase al mediador");

        // Termina la superada, con la vigente todavía en vuelo.
        await cut.InvokeAsync(() => primeraRetenida.TrySetResult(UnClienteEmpresarial));
        await primera;

        cut.Markup.Should().Contain("Buscando…",
            "la búsqueda de «otra» sigue en vuelo: el final de «lenta» no puede apagar su indicador");

        await cut.InvokeAsync(() => segundaRetenida.TrySetResult(UnTrabajador));
        await segunda;

        cut.Markup.Should().NotContain("Buscando…");
    }

    /// <summary>
    /// «Buscando…» no puede quedarse para siempre: una consulta que no vuelve (lenta o colgada, y que además ignora
    /// el token de cancelación) acaba en el mensaje de error con opción de reintentar. Antes del tope de espera, la
    /// paleta se quedaba en «Buscando…» indefinidamente (defecto de la auditoría visual del 07-11).
    /// </summary>
    [Fact]
    public async Task Una_busqueda_que_no_vuelve_no_deja_la_paleta_en_Buscando_para_siempre()
    {
        var mediador = new MediadorControlado();
        var cut = await RenderizarYAbrir(mediador, tiempoMaximoBusqueda: TimeSpan.FromSeconds(2));
        _ = mediador.Retener(r => r is BuscarGlobalQuery); // nunca se completa y no mira el token

        // Sin await: el evento no termina hasta que la búsqueda acaba (aquí, por el tope).
        var escritura = Input(cut).EscribirAsync("raccoon");
        await EsperarA(() => mediador.Enviados.OfType<BuscarGlobalQuery>().Any(), "que la búsqueda llegase al mediador");
        cut.Markup.Should().Contain("Buscando…", "mientras no vence el tope, la búsqueda sigue en vuelo");

        // Con el tope vencido el evento termina; sin él, esta espera no acaba nunca y el test falla por tiempo.
        (await Task.WhenAny(escritura, Task.Delay(TimeSpan.FromSeconds(8)))).Should().BeSameAs(escritura,
            "la búsqueda que no vuelve tiene que terminar por el tope de espera");
        await escritura;

        cut.Markup.Should().NotContain("Buscando…");
        cut.Find(".buscador-mensaje-error").TextContent.Should().Contain("No se pudo completar la búsqueda");
        mediador.TokensRecibidos.Any(t => t.IsCancellationRequested).Should().BeTrue(
            "al vencer el tope se cancela la consulta que seguía en vuelo");
    }

    /// <summary>
    /// El DbContext es scoped por circuito: una consulta soltada por el tope que aún no terminó (aquí, un handler que
    /// ignora el token) no puede convivir con la siguiente búsqueda («A second operation was started on this context»).
    /// La siguiente espera a que la abandonada acabe y entonces sí se lanza.
    /// </summary>
    [Fact]
    public async Task Tras_el_tope_la_siguiente_busqueda_espera_a_que_la_abandonada_termine()
    {
        var mediador = new MediadorControlado { Resultado = UnTrabajador };
        // Tope holgado frente a los 700 ms de la comprobación: un runner lento no debe convertir la espera en tope.
        var cut = await RenderizarYAbrir(mediador, tiempoMaximoBusqueda: TimeSpan.FromSeconds(4));
        var abandonada = mediador.Retener(r => r is BuscarGlobalQuery); // no mira el token: sigue viva tras el tope

        var primera = Input(cut).EscribirAsync("raccoon");
        await EsperarA(() => mediador.Enviados.OfType<BuscarGlobalQuery>().Any(), "que la primera búsqueda llegase al mediador");
        await primera; // termina por el tope, con la consulta aún en vuelo
        cut.Find(".buscador-mensaje-error");

        var segunda = Input(cut).EscribirAsync("juan");
        await Task.Delay(TimeSpan.FromMilliseconds(700));
        mediador.Enviados.OfType<BuscarGlobalQuery>().Should().ContainSingle(
            "mientras la consulta abandonada siga viva, la nueva no puede arrancar sobre el mismo DbContext");

        await cut.InvokeAsync(() => abandonada.TrySetResult(UnClienteEmpresarial));
        await EsperarA(() => mediador.Enviados.OfType<BuscarGlobalQuery>().Count() == 2,
            "que la segunda búsqueda se lance al terminar la abandonada");
        await segunda;

        cut.FindAll(".buscador-mensaje-error").Should().BeEmpty();
        cut.Find(".buscador-item-titulo").TextContent.Should().Contain("Juan Pérez");
    }

    /// <summary>El token del ciclo de vida viaja en TODAS las llamadas al mediador, no solo en la búsqueda.</summary>
    [Fact]
    public async Task El_token_del_ciclo_de_vida_viaja_en_la_busqueda_y_en_los_recientes()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("refri");

        mediador.Enviados.Should().Contain(e => e is ObtenerRecientesQuery).And.Contain(e => e is BuscarGlobalQuery);
        mediador.TokensRecibidos.Should().OnlyContain(t => t.CanBeCanceled,
            "un CancellationToken.None significa que esa llamada no se cancela nunca, ni siquiera al destruirse el componente");
    }

    /// <summary>
    /// Al destruirse el componente, el token del ciclo de vida queda
    /// cancelado — y el Dispose no lanza ni deja escapar nada.
    /// </summary>
    [Fact]
    public async Task Al_destruirse_el_componente_se_cancela_el_token_que_repartio()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("refri");

        var tokens = mediador.TokensRecibidos.Where(t => t.CanBeCanceled).ToList();
        tokens.Should().NotBeEmpty();
        tokens.Should().OnlyContain(t => !t.IsCancellationRequested);

        await cut.Instance.DisposeAsync();

        tokens.Should().OnlyContain(t => t.IsCancellationRequested);
    }

    /// <summary>
    /// Escribir después de que el componente se haya destruido no puede
    /// lanzar <see cref="ObjectDisposedException"/>: es el defecto concreto
    /// de leer el token del CTS de ciclo de vida <i>después</i> de un await,
    /// cuando un Dispose intermedio ya lo desechó y no hay nadie para
    /// recogerlo.
    /// </summary>
    [Fact]
    public async Task Escribir_despues_del_Dispose_no_lanza_ObjectDisposedException()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var cut = await RenderizarYAbrir(mediador);

        await cut.Instance.DisposeAsync();

        var escribirTrasDispose = async () =>
            await cut.InvokeAsync(() => cut.Instance.AbrirDesdeJs());

        await escribirTrasDispose.Should().NotThrowAsync();
    }

    // ---------------------------------------------------------------------
    // Contrato 2 — nada preparado para una entidad se ejecuta sobre otra
    // ---------------------------------------------------------------------

    /// <summary>
    /// La apertura tiene que limpiar la fila activa <b>ella misma</b>, y este
    /// test tuvo que corregirse dos veces para llegar a observarlo:
    ///
    /// <list type="number">
    /// <item>Cerraba con Escape antes de reabrir — y <c>Cerrar()</c> también
    /// pone el índice a -1, así que tapaba a la limpieza de
    /// <c>AbrirAsync</c>.</item>
    /// <item>Reabría sin recientes — y el estado inicial se quedaba entonces
    /// sin ninguna fila, con lo que "no hay fila activa" se cumplía de forma
    /// trivial aunque el índice se hubiese arrastrado intacto.</item>
    /// </list>
    ///
    /// De ahí las dos piezas de esta versión: se reabre con Ctrl+K estando ya
    /// abierto (<c>AbrirDesdeJs</c> sin pasar por <c>Cerrar</c>), que es el
    /// único camino donde esa guarda puede salvar el caso, y con recientes
    /// cargados, para que haya filas donde un arrastre sería visible.
    /// </summary>
    [Fact]
    public async Task Reabrir_el_palette_no_arrastra_la_fila_que_quedo_activa()
    {
        var mediador = new MediadorControlado
        {
            Resultado = UnClienteEmpresarial,
            Recientes =
            [
                new ItemRecienteDto("Trabajador", IdTrabajador, "Juan Pérez", "Montajes Ebro S.L.", "/trabajadores/22222222-2222-2222-2222-222222222222"),
                new ItemRecienteDto("Centro", null, "Centro Norte", "Centro", "/centros/33333333-3333-3333-3333-333333333333")
            ]
        };

        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("refri");
        await Input(cut).TeclaAsync("ArrowDown");

        cut.FindAll("[aria-selected=true]").Should().ContainSingle();

        await cut.InvokeAsync(() => cut.Instance.AbrirDesdeJs());

        cut.FindAll("a.buscador-item").Should().HaveCountGreaterThan(1,
            "control del instrumento: con una sola fila, «la primera» y «la que quedó» serían la misma");
        cut.FindAll("[aria-selected=true]").Should().ContainSingle().Which.Id.Should().Be("buscador-item-0",
            "al reabrir la selección vuelve a la primera fila, no a la que quedó en la apertura anterior");
    }

    /// <summary>
    /// Los "Recientes" que llegan tarde pertenecen a una apertura que ya se
    /// cerró: si se pintasen, el palette recién abierto mostraría —y
    /// ejecutaría con Enter— las filas de un contexto que ya no existe.
    /// </summary>
    [Fact]
    public async Task Los_recientes_de_una_apertura_superada_no_se_pintan_en_la_siguiente()
    {
        var mediador = new MediadorControlado();
        var viejos = new List<ItemRecienteDto>
        {
            new("Cliente", IdCliente, "Refrielectric S.A.", "Cliente", "/clientes?q=Refrielectric")
        };
        var nuevos = new List<ItemRecienteDto>
        {
            new("Trabajador", IdTrabajador, "Juan Pérez", "Montajes Ebro S.L.", "/trabajadores/22222222-2222-2222-2222-222222222222")
        };

        var retenida = mediador.Retener(r => r is ObtenerRecientesQuery);

        var cut = Renderizar(mediador);
        var primeraApertura = cut.InvokeAsync(() => cut.Instance.AbrirDesdeJs());
        await EsperarA(() => mediador.Enviados.OfType<ObtenerRecientesQuery>().Any(), "que la carga de recientes llegase al mediador");

        // Se cierra y se vuelve a abrir; esta vez los recientes responden al momento.
        await cut.InvokeAsync(() => cut.Instance.SaltarGrupoDesdeJs(retroceder: false));
        await Input(cut).TeclaAsync("Escape");
        mediador.Recientes = nuevos;
        await cut.InvokeAsync(() => cut.Instance.AbrirDesdeJs());

        // Llegan ahora los de la apertura cerrada.
        await cut.InvokeAsync(() => retenida.TrySetResult(viejos));
        await primeraApertura;

        cut.Markup.Should().NotContain("Refrielectric",
            "esos recientes se pidieron para una apertura que ya se cerró");
        cut.Markup.Should().Contain("Juan Pérez");
    }

    // ---------------------------------------------------------------------
    // Contrato 3 — reentrada
    // ---------------------------------------------------------------------

    /// <summary>
    /// La guarda de reentrada de <c>Seleccionar</c> se reinicia al reabrir el
    /// palette, que es el cambio de contexto. Importa porque una guarda que
    /// no se reinicie no falla de forma ruidosa: deja el palette vivo pero
    /// inerte — se abre, busca y resalta, y ningún Enter ni ningún clic
    /// vuelve a navegar en lo que dure el circuito.
    ///
    /// <para><b>Hueco declarado</b>: lo que este test NO demuestra es el otro
    /// lado de la guarda, que un segundo evento ya en vuelo quede absorbido.
    /// No es observable con bUnit: el renderer procesa el re-render dentro
    /// del propio disparo del primer clic y rechaza el segundo con
    /// <c>UnknownEventHandlerIdException</c> ("no event handler with ID …"),
    /// así que la guarda ni siquiera llega a ejercitarse. Se intentó por dos
    /// vías —nodo crudo de AngleSharp y dos disparos dentro del mismo
    /// <c>InvokeAsync</c>— y las dos mueren en ese mismo punto. Queda para un
    /// E2E con Playwright, donde el doble clic real sí sale del
    /// navegador.</para>
    /// </summary>
    [Fact]
    public async Task La_guarda_de_reentrada_se_reinicia_al_reabrir_el_palette()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("refri");

        await cut.InvokeAsync(() => cut.Find("a.buscador-item").ClickAsync());

        mediador.Enviados.OfType<RegistrarUsoRecienteCommand>().Should().ContainSingle();
        cut.FindAll(".buscador-panel").Should().BeEmpty("seleccionar cierra el palette");

        await cut.InvokeAsync(() => cut.Instance.AbrirDesdeJs());
        await Input(cut).EscribirAsync("refri");
        await cut.InvokeAsync(() => cut.Find("a.buscador-item").ClickAsync());

        mediador.Enviados.OfType<RegistrarUsoRecienteCommand>().Should().HaveCount(2,
            "si la guarda no se reiniciase al abrir, el palette quedaría abierto pero inerte tras la primera selección");
    }

    // ---------------------------------------------------------------------
    // Contrato 4 — desenlaces honestos
    // ---------------------------------------------------------------------

    /// <summary>
    /// Un fallo de la búsqueda no puede acabar mostrándose como un vacío ni
    /// como "sin resultados": antes dejaba el resultado en null con el
    /// indicador ya apagado, y el panel no pintaba absolutamente nada.
    /// </summary>
    [Fact]
    public async Task Un_fallo_de_la_busqueda_se_dice_y_no_se_disfraza_de_vacio()
    {
        var mediador = new MediadorControlado { FalloDeBusqueda = new InvalidOperationException("la base no responde") };
        var cut = await RenderizarYAbrir(mediador);

        await Input(cut).EscribirAsync("refri");

        cut.FindAll(".buscador-mensaje-error").Should().ContainSingle();
        cut.Markup.Should().NotContain("Sin resultados",
            "un fallo no es la misma noticia que «no hay nada»");
    }

    /// <summary>
    /// Una cancelación que no viene del usuario (un handler que se cancela por su cuenta, un timeout interno que
    /// se propaga como cancelación) tampoco puede disfrazarse de «Sin resultados»: solo se calla la cancelación
    /// del token del propio componente. Antes, todo <see cref="OperationCanceledException"/> se ignoraba.
    /// </summary>
    [Fact]
    public async Task Una_busqueda_cancelada_por_el_handler_sin_cancelar_el_token_se_dice_como_error()
    {
        var mediador = new MediadorControlado { FalloDeBusqueda = new OperationCanceledException("cancelada por el handler") };
        var cut = await RenderizarYAbrir(mediador);

        await Input(cut).EscribirAsync("refri");

        cut.FindAll(".buscador-mensaje-error").Should().ContainSingle();
        cut.Markup.Should().NotContain("Sin resultados",
            "una cancelación ajena al usuario no es lo mismo que «no hay nada»");
        cut.Markup.Should().NotContain("Buscando…");
    }

    /// <summary>"Sin resultados" nombra lo que se escribió: no es lo mismo que decir que no hay nada en la cartera.</summary>
    [Fact]
    public async Task Sin_resultados_nombra_el_termino_escrito_y_el_ambito()
    {
        var mediador = new MediadorControlado { Resultado = SinNada };
        var cut = await RenderizarYAbrir(mediador);

        await Input(cut).EscribirAsync("ir a zzzqqq");

        var mensaje = cut.Find(".buscador-vacio-texto").TextContent;
        mensaje.Should().Contain("zzzqqq").And.Contain("empresa activa").And.NotContain("tu cartera");
    }

    /// <summary>
    /// Ronda 2 de la revisión visual: si hay filas que ofrecer («Crear empresa «x»»…) se ven solo las
    /// filas, sin el aviso «Sin resultados» encima; el bloque con icono y enlace queda para cuando no hay
    /// ninguna fila.
    /// </summary>
    [Fact]
    public async Task Con_acciones_que_ofrecer_no_se_pinta_el_aviso_sin_resultados()
    {
        var mediador = new MediadorControlado { Resultado = SinNada };
        var cut = await RenderizarYAbrir(mediador);

        await Input(cut).EscribirAsync("zzzqqq");

        cut.FindAll(".buscador-item-titulo").Select(t => t.TextContent).Should()
            .Contain(t => t.Contains("Crear empresa «zzzqqq»", StringComparison.Ordinal), "control: hay acciones que ofrecer");
        cut.FindAll(".buscador-mensaje").Should().BeEmpty();
        cut.FindAll(".buscador-vacio").Should().BeEmpty();
        cut.Markup.Should().NotContain("Sin resultados");
    }

    /// <summary>D-14: con el nombre de la empresa activa resuelto, el pie y el vacío la nombran.</summary>
    [Fact]
    public async Task El_pie_y_el_vacio_nombran_la_empresa_activa()
    {
        var activa = new ClienteAutorizadoDto(Guid.NewGuid(), "Empresa D", EsOrigen: true);
        var mediador = new MediadorControlado { Resultado = SinNada, Autorizados = [activa] };
        var cut = await RenderizarYAbrir(mediador);

        cut.WaitForAssertion(() => cut.Find(".buscador-ambito").TextContent.Should().Be("Buscando en: Empresa D"));

        await Input(cut).EscribirAsync("ir a zzzqqq");

        cut.Find(".buscador-vacio-texto").TextContent.Should().Contain("«ir a zzzqqq» en Empresa D")
            .And.NotContain("selector", "con un único Tenant no hay selector que aconsejar");
    }

    /// <summary>D-14: en el estado 4a no hay empresa activa que nombrar; el Tenant de origen no es una empresa de la cartera.</summary>
    [Fact]
    public async Task En_el_estado_4a_el_pie_no_nombra_el_Tenant_de_origen_y_aconseja_el_selector()
    {
        var origen = new ClienteAutorizadoDto(Guid.NewGuid(), "Operador CAE", EsOrigen: true);
        var cartera = new ClienteAutorizadoDto(Guid.NewGuid(), "Empresa D", EsOrigen: false, EsGestionadoPorOperacion: true, EsCarteraGestorCae: true);
        var mediador = new MediadorControlado { Resultado = SinNada, Autorizados = [origen, cartera] };
        var cut = await RenderizarYAbrir(mediador);

        cut.WaitForAssertion(() => cut.Find(".buscador-ambito").TextContent.Should().Be("Buscando en: la empresa activa"));
        cut.Markup.Should().NotContain("Operador CAE");

        await Input(cut).EscribirAsync("ir a zzzqqq");

        cut.Find(".buscador-vacio-texto").TextContent.Should().Contain("selector");
    }

    /// <summary>Un fallo de "Recientes" no puede tumbar el palette: sigue abierto y usable.</summary>
    [Fact]
    public async Task Un_fallo_al_cargar_recientes_deja_el_palette_abierto_y_usable()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var retenida = mediador.Retener(r => r is ObtenerRecientesQuery);

        var cut = Renderizar(mediador);
        var apertura = cut.InvokeAsync(() => cut.Instance.AbrirDesdeJs());
        await EsperarA(() => mediador.Enviados.OfType<ObtenerRecientesQuery>().Any(), "que la carga de recientes llegase al mediador");

        await cut.InvokeAsync(() => retenida.TrySetException(new InvalidOperationException("sin historial")));
        await apertura;

        cut.FindAll(".buscador-panel").Should().ContainSingle("el palette no depende de los recientes para funcionar");

        await Input(cut).EscribirAsync("refri");
        cut.FindAll("a.buscador-item").Should().NotBeEmpty();
    }

    // ------------------ Hallazgos de la revisión de Codex sobre esta rama

    /// <summary>
    /// El registro de «recientes» era la ÚNICA llamada al mediador sin el token
    /// del ciclo de vida, justo lo contrario de lo que promete el comentario de
    /// la clase. Al elegir una fila y navegar, seguía trabajando para un
    /// componente que ya podía estar retirado. El caso que vigilaba los tokens
    /// no llegaba a ejercitarlo: solo miraba la búsqueda y la carga inicial.
    /// </summary>
    [Fact]
    public async Task El_registro_del_reciente_al_elegir_una_fila_tambien_viaja_con_el_token_del_ciclo()
    {
        var mediador = new MediadorControlado { Resultado = UnClienteEmpresarial };
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("refri");
        await Input(cut).TeclaAsync("Enter");

        await EsperarA(() => mediador.Enviados.OfType<RegistrarUsoRecienteCommand>().Any(),
            "que el registro del reciente llegase al mediador");

        mediador.TokensRecibidos.Should().OnlyContain(t => t.CanBeCanceled,
            "un CancellationToken.None significa que esa llamada no se cancela nunca, ni siquiera al destruirse el componente");
    }

    [Fact]
    public async Task El_rechazo_del_registro_no_impide_volver_a_usar_el_buscador()
    {
        var mediador = new MediadorControlado
        {
            Resultado = UnClienteEmpresarial,
            ResultadoDeRegistro = CaeManager.Domain.Common.Result.Fallo(
                CaeManager.Domain.Common.Error.Crear("Reciente.UrlDestinoInvalida", "El destino debe ser una ruta local segura."))
        };
        var cut = await RenderizarYAbrir(mediador);
        await Input(cut).EscribirAsync("refri");
        await Input(cut).TeclaAsync("Enter");
        mediador.Enviados.OfType<RegistrarUsoRecienteCommand>().Should().ContainSingle();

        await cut.InvokeAsync(() => cut.Instance.AbrirDesdeJs());
        await Input(cut).EscribirAsync("refri");
        await Input(cut).TeclaAsync("Enter");

        mediador.Enviados.OfType<RegistrarUsoRecienteCommand>().Should().HaveCount(2);
    }

    /// <summary>
    /// Un reciente guardado lleva el subtítulo tal y como lo emitió el handler
    /// —para la contraparte de una Relación Empresarial, «Cliente»—, que desde
    /// la decisión de rótulo del 2026-10-09 es justo lo que dice la pantalla. Lo
    /// que este test vigila es que el reciente no vuelva al rótulo largo: con
    /// el rótulo igual al literal del handler ya no puede distinguir si el
    /// subtítulo pasa o no por la traducción de papeles (límite declarado).
    /// </summary>
    [Fact]
    public async Task Un_reciente_de_contraparte_se_lee_como_Cliente_y_no_con_el_rotulo_largo()
    {
        var mediador = new MediadorControlado
        {
            Recientes = [new ItemRecienteDto("Cliente", IdCliente, "Refrielectric S.A.", "Cliente", "/clientes?q=Refrielectric")]
        };

        var cut = await RenderizarYAbrir(mediador);
        await EsperarA(() => mediador.Enviados.OfType<ObtenerRecientesQuery>().Any(), "que los recientes llegasen al mediador");
        cut.WaitForAssertion(() => cut.FindAll("a.buscador-item").Should().NotBeEmpty(
            "control del instrumento: sin filas, las aserciones de abajo se cumplirían solas"));

        SinEspaciosDeMas(cut.Find("a.buscador-item").TextContent).Should().Contain("Cliente",
            "la contraparte de una Relación Empresarial se rotula «Cliente»")
            .And.NotContain("Cliente empresarial", "el rótulo largo no vuelve a la pantalla (decisión del 2026-10-09)");
    }
}
