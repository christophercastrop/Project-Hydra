using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadoresContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAsignacionesContratoTec;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Contrato de acceso de la Empresa contratista con «Asignar Trabajadores» (maqueta «Acceso a Centros · confirmar, asignar y
/// emitir», tableros 2.1, 2.2 y 2.4): un test por elemento y por estado de la página y del drawer.
/// </summary>
public sealed class InboundAsignacionesContratoTecTests : BunitContext
{
    private static readonly Guid ContratoId = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid CentroId = Guid.Parse("dddddddd-0000-0000-0000-000000000001");
    private static readonly Guid AsignacionConfirmadaId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001");
    private static readonly Guid AsignacionPendienteId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000002");
    private static readonly Guid LuciaId = Guid.Parse("ffffffff-0000-0000-0000-000000000001");
    private static readonly Guid MarcosId = Guid.Parse("ffffffff-0000-0000-0000-000000000002");
    private static readonly Guid AnaId = Guid.Parse("ffffffff-0000-0000-0000-000000000003");

    public InboundAsignacionesContratoTecTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddSingleton(new ToastService());
    }

    private static DetalleContratoTec Detalle(
        EstadoContratoTec estado = EstadoContratoTec.Activo,
        IReadOnlyList<TrabajadorAsignableTec>? trabajadores = null,
        string? empresa = "Montajes Norte S.L.") =>
        new(ContratoId, CentroId, "Fábrica Vigo Bouzas", "Conservas Rías Altas S.A.", empresa, estado,
            new DateOnly(2026, 12, 14), new DateOnly(2027, 12, 14),
            [
                new AsignacionTec(AsignacionConfirmadaId, "Lucía Pérez Gil", "Soldadora", "****678Z", EsNie: false, Confirmada: true),
                new AsignacionTec(AsignacionPendienteId, "Ana Ruiz Sanz", null, "****772D", EsNie: true, Confirmada: false),
            ],
            trabajadores ??
            [
                new TrabajadorAsignableTec(LuciaId, "Lucía Pérez Gil", "Soldadora", YaAsignado: true),
                new TrabajadorAsignableTec(MarcosId, "Marcos Vidal Roca", "Electricista", YaAsignado: false),
                new TrabajadorAsignableTec(AnaId, "Ana Ruiz Sanz", null, YaAsignado: false),
            ],
            PuedeAsignar: true);

    private sealed class AsignacionesDoble(DetalleContratoTec? detalle) : IAsignacionesContratoTenantTec
    {
        public int VecesObtenido { get; private set; }
        public bool FallaAlCargar { get; set; }
        public Task<DetalleContratoTec?>? CargaRetenida { get; set; }
        public Task<ResultadoAsignacionTec>? AsignacionRetenida { get; set; }
        public ResultadoAsignacionTec Resultado { get; set; } = ResultadoAsignacionTec.Hecho;
        public bool FallaAlAsignar { get; set; }
        public List<IReadOnlyList<Guid>> Asignados { get; } = [];
        public (Guid Contrato, Guid Centro)? Destino { get; private set; }

        public Task<DetalleContratoTec?> ObtenerAsync(Guid contratoAccesoId, CancellationToken ct = default)
        {
            VecesObtenido++;
            if (CargaRetenida is { } retenida)
                return retenida;
            return FallaAlCargar ? throw new InvalidOperationException("caída") : Task.FromResult(detalle);
        }

        public Task<ResultadoAsignacionTec> AsignarAsync(
            Guid contratoAccesoId, Guid centroId, IReadOnlyList<Guid> trabajadorIds, CancellationToken ct = default)
        {
            Destino = (contratoAccesoId, centroId);
            Asignados.Add(trabajadorIds);
            if (FallaAlAsignar)
                throw new InvalidOperationException("caída al asignar");
            return AsignacionRetenida ?? Task.FromResult(Resultado);
        }
    }

    private IRenderedComponent<DetalleContratoAccesoTec> Pintar(AsignacionesDoble doble)
    {
        Services.AddScoped<IAsignacionesContratoTenantTec>(_ => doble);
        return Render<DetalleContratoAccesoTec>(p => p.Add(c => c.ContratoAccesoId, ContratoId));
    }

    private IRenderedComponent<AsignarTrabajadoresDrawer> PintarDrawer(
        AsignacionesDoble doble, DetalleContratoTec detalle, Action? alAsignar = null, Action<bool>? alCambiarVisible = null)
    {
        Services.AddScoped<IAsignacionesContratoTenantTec>(_ => doble);
        return Render<AsignarTrabajadoresDrawer>(p => p
            .Add(c => c.Visible, true)
            .Add(c => c.Detalle, detalle)
            .Add(c => c.AlAsignar, () => alAsignar?.Invoke())
            .Add(c => c.VisibleChanged, v => alCambiarVisible?.Invoke(v)));
    }

    /// <summary>El primario del pie del drawer (lo pinta el kit, va el último): «Asignar…».</summary>
    private static IElement Primario<T>(IRenderedComponent<T> cut) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.FindAll("[role=dialog] button").Last(b => b.TextContent.Trim().StartsWith("Asignar", StringComparison.Ordinal));

    private static bool HayPrimario<T>(IRenderedComponent<T> cut) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.FindAll("[role=dialog] button").Any(b => b.TextContent.Trim().StartsWith("Asignar", StringComparison.Ordinal));

    private static void Marcar<T>(IRenderedComponent<T> cut, Guid trabajadorId) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.Find($"label[data-trabajador='{trabajadorId}'] input").Change(true);

    // ---------- Página (2.1) ----------

    [Fact]
    public void Mientras_carga_ensena_el_esqueleto_y_ninguna_tabla()
    {
        var carga = new TaskCompletionSource<DetalleContratoTec?>();
        var cut = Pintar(new AsignacionesDoble(Detalle()) { CargaRetenida = carga.Task });

        cut.Find("[aria-busy=true]").Should().NotBeNull();
        cut.FindAll("table").Should().BeEmpty();
    }

    [Fact]
    public void Si_falla_la_carga_avisa_y_deja_volver_a_cargar()
    {
        var doble = new AsignacionesDoble(Detalle()) { FallaAlCargar = true };
        var cut = Pintar(doble);

        cut.Markup.Should().Contain("No se han podido cargar los contratos de acceso");
        cut.FindAll("table").Should().BeEmpty();

        doble.FallaAlCargar = false;
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Volver a cargar contratos").Click();

        doble.VecesObtenido.Should().Be(2);
        cut.Find("table").Should().NotBeNull();
    }

    [Fact]
    public void Si_el_contrato_no_es_de_quien_mira_sale_no_encontrado()
    {
        var cut = Pintar(new AsignacionesDoble(null));

        cut.Markup.Should().Contain("No encontramos este contrato de acceso entre los tuyos");
        cut.FindAll("table").Should().BeEmpty();
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Contains("Asignar Trabajadores"));
    }

    [Fact]
    public void Cabecera_con_Centro_Cliente_vigencia_y_estado_y_migas_hasta_la_lista()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle()));

        cut.Find("h1").TextContent.Should().Contain("Fábrica Vigo Bouzas");
        cut.Markup.Should().Contain("Conservas Rías Altas S.A.").And.Contain("14/12/2026 – 14/12/2027");
        cut.FindAll(".badge").Should().Contain(b => b.TextContent.Contains("Activo"));
        cut.Markup.Should().Contain("Mis contratos de acceso");
    }

    [Fact]
    public void Con_el_contrato_Activo_el_primario_abre_el_drawer()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle()));

        var primario = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Asignar Trabajadores");
        primario.HasAttribute("disabled").Should().BeFalse();
        cut.FindAll("[data-acepta-antes]").Should().BeEmpty();
        cut.FindAll("[role=dialog]").Should().BeEmpty();

        primario.Click();

        cut.Find("[role=dialog]").TextContent.Should().Contain("Fábrica Vigo Bouzas · Conservas Rías Altas S.A.");
    }

    [Fact]
    public void Pendiente_de_aceptar_deshabilita_el_primario_con_su_motivo()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle(EstadoContratoTec.PendienteDeAceptar)));

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Asignar Trabajadores").HasAttribute("disabled").Should().BeTrue();
        cut.Find("[data-acepta-antes]").TextContent.Should().Be("Acepta antes el contrato");
    }

    /// <summary>
    /// Hallazgo 3 de Codex en la PR #483: quien lee sin la autoridad de los Commands de asignar (el Administrador de un Operador
    /// CAE externo) ve el contrato, pero ni el primario ni el drawer.
    /// </summary>
    [Fact]
    public void Sin_autoridad_para_asignar_no_hay_primario_ni_drawer()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle() with { PuedeAsignar = false }));

        cut.Find("h1").TextContent.Should().Contain("Fábrica Vigo Bouzas");
        cut.FindAll("[data-asignacion]").Should().HaveCount(2);
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Contains("Asignar"));
        cut.FindAll("[data-acepta-antes]").Should().BeEmpty();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public void Finalizado_deshabilita_el_primario_sin_pedir_que_se_acepte()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle(EstadoContratoTec.Finalizado)));

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Asignar Trabajadores").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("[data-acepta-antes]").Should().BeEmpty();
    }

    [Fact]
    public void La_tarjeta_cuenta_las_asignaciones_pendientes_de_confirmar()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle()));

        var tarjeta = cut.Find(".tarjeta-metrica");
        tarjeta.TextContent.Should().Contain("Pendientes de confirmar").And.Contain("1").And.Contain("No ocupan máximo hasta que se confirmen");
    }

    [Fact]
    public void La_fila_confirmada_dice_Asignado_y_la_pendiente_lleva_su_badge()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle()));

        var confirmada = cut.Find($"tr[data-asignacion='{AsignacionConfirmadaId}']");
        confirmada.TextContent.Should().Contain("Lucía Pérez Gil").And.Contain("Soldadora").And.Contain("Asignado");
        confirmada.QuerySelectorAll(".badge").Should().BeEmpty();

        var pendiente = cut.Find($"tr[data-asignacion='{AsignacionPendienteId}']");
        pendiente.QuerySelector(".badge")!.TextContent.Should().Contain("Pendiente de confirmar");
    }

    [Fact]
    public void El_documento_va_enmascarado_con_DNI_o_NIE()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle()));

        cut.Find($"tr[data-asignacion='{AsignacionConfirmadaId}']").TextContent.Should().Contain("DNI ****678Z");
        cut.Find($"tr[data-asignacion='{AsignacionPendienteId}']").TextContent.Should().Contain("NIE ****772D");
    }

    [Fact]
    public void Cabeceras_de_la_tabla_y_pie_con_la_hora_de_los_datos()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle()));

        cut.FindAll("thead th").Select(th => th.TextContent.Trim()).Should().Equal("Trabajador", "Documento", "Asignación");
        cut.Markup.Should().Contain("Datos de las ");
    }

    [Fact]
    public void Sin_jerga_interna_en_la_pagina()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle()));
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Asignar Trabajadores").Click();

        var texto = string.Concat(cut.Nodes.Select(n => n.TextContent));
        foreach (var jerga in new[] { "Tenant", "TEC", "TCE", "Inbound" })
            texto.Should().NotContain(jerga);
    }

    [Fact]
    public void La_lista_de_contratos_enlaza_al_detalle()
    {
        var contrato = new ContratoAccesoTec(ContratoId, "Fábrica Vigo Bouzas", EstadoContratoTec.Activo, new DateOnly(2026, 12, 14), null);
        Services.AddScoped<IContratosAccesoTenantTec>(_ => new ContratosFijos(
            [new ClienteContratosTec(Guid.NewGuid(), "Conservas Rías Altas S.A.", ConfirmacionClienteTec.Confirmado, [contrato])]));

        var cut = Render<MisContratosAcceso>();

        var enlace = cut.Find("a[data-enlace-contrato]");
        enlace.GetAttribute("href").Should().Be($"/inbound/mis-contratos-acceso/{ContratoId}");
        enlace.TextContent.Should().Be("Fábrica Vigo Bouzas");
    }

    [Fact]
    public void Tras_asignar_cierra_el_drawer_y_vuelve_a_leer_el_contrato()
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Asignar Trabajadores").Click();

        Marcar(cut, MarcosId);
        Primario(cut).Click();

        doble.Asignados.Should().ContainSingle().Which.Should().Equal(MarcosId);
        doble.Destino.Should().Be((ContratoId, CentroId));
        doble.VecesObtenido.Should().Be(2);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    // ---------- Drawer (2.2 y 2.4) ----------

    [Fact]
    public void Drawer_lista_los_Trabajadores_de_la_Empresa_con_el_aviso_de_pendientes()
    {
        var cut = PintarDrawer(new AsignacionesDoble(null), Detalle());

        cut.Markup.Should().Contain("Trabajadores de Montajes Norte S.L.");
        cut.FindAll("label[data-trabajador]").Should().HaveCount(3);
        cut.Find($"label[data-trabajador='{MarcosId}']").TextContent.Should().Contain("Marcos Vidal Roca").And.Contain("Electricista");
        cut.Markup.Should().Contain("Quedarán «Pendiente de confirmar»: Conservas Rías Altas S.A. confirma o rechaza la asignación.");
        cut.Find("[data-seleccionados]").TextContent.Should().Be("0 seleccionados");
    }

    [Fact]
    public void Drawer_el_ya_asignado_va_marcado_y_bloqueado()
    {
        var cut = PintarDrawer(new AsignacionesDoble(null), Detalle());

        var fila = cut.Find($"label[data-trabajador='{LuciaId}']");
        fila.ClassList.Should().Contain("bloqueada");
        fila.TextContent.Should().Contain("Ya asignado");
        var casilla = fila.QuerySelector("input")!;
        casilla.HasAttribute("disabled").Should().BeTrue();
        casilla.HasAttribute("checked").Should().BeTrue();
    }

    [Fact]
    public void Drawer_sin_seleccion_el_primario_esta_deshabilitado()
    {
        var cut = PintarDrawer(new AsignacionesDoble(null), Detalle());

        Primario(cut).HasAttribute("disabled").Should().BeTrue();
        Primario(cut).TextContent.Trim().Should().Be("Asignar Trabajadores");
    }

    [Fact]
    public void Drawer_seleccionar_cuenta_en_la_cabecera_y_en_el_primario()
    {
        var cut = PintarDrawer(new AsignacionesDoble(null), Detalle());

        Marcar(cut, MarcosId);
        cut.Find("[data-seleccionados]").TextContent.Should().Be("1 seleccionado");
        Primario(cut).TextContent.Trim().Should().Be("Asignar 1 Trabajador");
        cut.Find($"label[data-trabajador='{MarcosId}']").ClassList.Should().Contain("marcada");

        Marcar(cut, AnaId);
        cut.Find("[data-seleccionados]").TextContent.Should().Be("2 seleccionados");
        Primario(cut).TextContent.Trim().Should().Be("Asignar 2 Trabajadores");
        Primario(cut).HasAttribute("disabled").Should().BeFalse();
    }

    /// <summary>
    /// Hallazgo 4 de Codex en la PR #483: el tope del Command (200) también en la selección y en el envío, sin texto nuevo. Al
    /// llegar, los no marcados se deshabilitan, el contador dice cuántos hay y se envían exactamente 200.
    /// </summary>
    [Fact]
    public void Drawer_al_llegar_al_tope_deshabilita_los_no_marcados_y_envia_el_tope()
    {
        var tope = CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadoresContratoAcceso
            .AsignarTrabajadoresContratoAccesoCommandValidator.MaximoPorPeticion;
        var todos = Enumerable.Range(0, tope + 1)
            .Select(i => new TrabajadorAsignableTec(Guid.NewGuid(), $"Persona {i:D3}", null, YaAsignado: false)).ToList();
        var doble = new AsignacionesDoble(null);
        var cut = PintarDrawer(doble, Detalle(trabajadores: todos));

        foreach (var t in todos.Take(tope))
            Marcar(cut, t.TrabajadorId);

        cut.Find("[data-seleccionados]").TextContent.Should().Be($"{tope} seleccionados");
        cut.Find($"label[data-trabajador='{todos[tope].TrabajadorId}'] input").HasAttribute("disabled").Should().BeTrue();
        cut.Find($"label[data-trabajador='{todos[0].TrabajadorId}'] input").HasAttribute("disabled").Should().BeFalse("se puede desmarcar");

        Primario(cut).Click();

        doble.Asignados.Should().ContainSingle().Which.Should().HaveCount(tope);
    }

    [Fact]
    public async Task El_adaptador_no_manda_una_tanda_por_encima_del_tope()
    {
        var mediador = new MediadorFijo(alAsignar: Result.Exito<IReadOnlyList<Guid>>([]));
        var ids = Enumerable.Range(0, 201).Select(_ => Guid.NewGuid()).ToList();

        (await Adaptador(mediador).AsignarAsync(ContratoId, CentroId, ids)).Should().Be(ResultadoAsignacionTec.Error);
        mediador.Recibidos.Should().BeEmpty("una tanda por encima del tope no llega al Command");
    }

    [Fact]
    public async Task Drawer_el_buscador_filtra_por_nombre()
    {
        var cut = PintarDrawer(new AsignacionesDoble(null), Detalle());

        cut.Find("input[type=search]").GetAttribute("placeholder").Should().Be("Buscar Trabajador");
        await cut.Find("input[type=search]").InputAsync("marcos");

        cut.WaitForAssertion(() => cut.FindAll("label[data-trabajador]").Should().ContainSingle()
            .Which.GetAttribute("data-trabajador").Should().Be(MarcosId.ToString()));
    }

    [Fact]
    public void Drawer_Dar_de_alta_Trabajador_enlaza_a_Trabajadores_y_va_sin_icono()
    {
        var cut = PintarDrawer(new AsignacionesDoble(null), Detalle());

        var alta = cut.FindAll("a").Single(a => a.TextContent.Trim() == "Dar de alta Trabajador");
        alta.GetAttribute("href").Should().Be("/trabajadores");
        alta.QuerySelectorAll("svg").Should().BeEmpty();
    }

    [Fact]
    public void Drawer_vacio_cuando_no_queda_nadie_por_asignar()
    {
        var todos = new List<TrabajadorAsignableTec> { new(LuciaId, "Lucía Pérez Gil", "Soldadora", YaAsignado: true) };
        var cut = PintarDrawer(new AsignacionesDoble(null), Detalle(trabajadores: todos));

        cut.Markup.Should().Contain("No hay Trabajadores para asignar").And.Contain("Todos tus Trabajadores ya están asignados");
        cut.FindAll("label[data-trabajador]").Should().BeEmpty();
        HayPrimario(cut).Should().BeFalse();
        cut.FindAll("a").Single(a => a.TextContent.Trim() == "Dar de alta Trabajador").GetAttribute("href").Should().Be("/trabajadores");
    }

    [Fact]
    public void Drawer_mientras_asigna_ensena_la_carga_y_bloquea_el_pie()
    {
        var asignacion = new TaskCompletionSource<ResultadoAsignacionTec>();
        var cut = PintarDrawer(new AsignacionesDoble(null) { AsignacionRetenida = asignacion.Task }, Detalle());

        Marcar(cut, MarcosId);
        Primario(cut).Click();

        cut.Find("[aria-busy=true]").Should().NotBeNull();
        cut.FindAll("label[data-trabajador]").Should().BeEmpty();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cancelar").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void Drawer_si_falla_avisa_y_conserva_la_seleccion()
    {
        var doble = new AsignacionesDoble(null) { Resultado = ResultadoAsignacionTec.Error };
        var asignado = false;
        var cut = PintarDrawer(doble, Detalle(), alAsignar: () => asignado = true);

        Marcar(cut, MarcosId);
        Marcar(cut, AnaId);
        Primario(cut).Click();

        cut.Markup.Should().Contain("No se ha podido asignar a los Trabajadores").And.Contain("No se ha guardado ninguna asignación");
        cut.Find("[data-seleccionados]").TextContent.Should().Be("2 seleccionados");
        cut.Find($"label[data-trabajador='{MarcosId}'] input").HasAttribute("checked").Should().BeTrue();
        asignado.Should().BeFalse();
    }

    [Fact]
    public void Drawer_si_el_servicio_lanza_es_el_mismo_error()
    {
        var cut = PintarDrawer(new AsignacionesDoble(null) { FallaAlAsignar = true }, Detalle());

        Marcar(cut, MarcosId);
        Primario(cut).Click();

        cut.Markup.Should().Contain("No se ha podido asignar a los Trabajadores");
        cut.Find("[data-seleccionados]").TextContent.Should().Be("1 seleccionado");
    }

    [Fact]
    public void Drawer_sin_permiso_lo_explica_y_solo_deja_cerrar()
    {
        bool? visible = null;
        var cut = PintarDrawer(new AsignacionesDoble(null) { Resultado = ResultadoAsignacionTec.SinPermiso }, Detalle(), alCambiarVisible: v => visible = v);

        Marcar(cut, MarcosId);
        Primario(cut).Click();

        cut.Find("[data-sin-permiso]").TextContent.Should().Contain("Solo un Administrador de Montajes Norte S.L. puede asignar o retirar Trabajadores");
        cut.FindAll("label[data-trabajador]").Should().BeEmpty();
        HayPrimario(cut).Should().BeFalse();
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Cerrar").And.NotContain("Cancelar");

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cerrar").Click();
        visible.Should().BeFalse("no hay selección que descartar: «Cerrar» cierra sin preguntar");
    }

    [Fact]
    public void Drawer_al_acertar_limpia_avisa_a_la_pagina_y_se_cierra()
    {
        var asignado = false;
        bool? visible = null;
        var cut = PintarDrawer(new AsignacionesDoble(null), Detalle(), () => asignado = true, v => visible = v);

        Marcar(cut, AnaId);
        Primario(cut).Click();

        asignado.Should().BeTrue();
        visible.Should().BeFalse();
    }

    [Fact]
    public void Drawer_cancelar_sin_seleccion_cierra_sin_asignar()
    {
        var doble = new AsignacionesDoble(null);
        bool? visible = null;
        var cut = PintarDrawer(doble, Detalle(), alCambiarVisible: v => visible = v);

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cancelar").Click();

        visible.Should().BeFalse();
        doble.Asignados.Should().BeEmpty();
    }

    // ---------- Adaptador con backend ----------

    [Fact]
    public void En_ejecucion_la_pagina_usa_el_adaptador_con_backend()
    {
        var servicios = new ServiceCollection();
        servicios.AddInboundTenantTec();

        servicios.Should().ContainSingle(d => d.ServiceType == typeof(IAsignacionesContratoTenantTec))
            .Which.ImplementationType.Should().Be(typeof(AsignacionesContratoTenantTecConBackend));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_adaptador_traduce_la_Query_y_une_nombre_y_apellidos(bool puedeAsignar)
    {
        var dto = new AsignacionesContratoTecDto(ContratoId, CentroId, null, "Conservas Rías Altas S.A.", "Montajes Norte S.L.", "Activo",
            new DateOnly(2026, 12, 14), null,
            [new AsignacionContratoTecDto(AsignacionPendienteId, AnaId, "Ana", "Ruiz Sanz", null, "****772D", EsNie: true, Confirmada: false)],
            [new TrabajadorAsignableTecDto(MarcosId, "Marcos", "Vidal Roca", "Electricista", YaAsignado: false)], PuedeAsignar: puedeAsignar);
        var mediador = new MediadorFijo(detalle: dto);

        var detalle = await Adaptador(mediador).ObtenerAsync(ContratoId);

        mediador.Recibidos.Should().ContainSingle().Which.Should().Be(new ObtenerAsignacionesContratoTecQuery(ContratoId));
        detalle!.ContratoAccesoId.Should().Be(ContratoId);
        detalle.CentroId.Should().Be(CentroId);
        detalle.Centro.Should().Be("Centro sin nombre disponible");
        detalle.Estado.Should().Be(EstadoContratoTec.Activo);
        detalle.Asignaciones.Should().ContainSingle().Which.Should().Be(
            new AsignacionTec(AsignacionPendienteId, "Ana Ruiz Sanz", null, "****772D", true, false));
        detalle.Trabajadores.Should().ContainSingle().Which.Should().Be(
            new TrabajadorAsignableTec(MarcosId, "Marcos Vidal Roca", "Electricista", false));
        detalle.PuedeAsignar.Should().Be(puedeAsignar, "la autoridad de asignar viaja tal cual desde la Query");
    }

    [Fact]
    public async Task El_adaptador_devuelve_null_si_la_Query_no_deja_ver_nada()
    {
        (await Adaptador(new MediadorFijo(detalle: null)).ObtenerAsync(ContratoId)).Should().BeNull();
    }

    [Fact]
    public async Task El_adaptador_manda_un_solo_Command_en_lote()
    {
        var mediador = new MediadorFijo(alAsignar: Result.Exito<IReadOnlyList<Guid>>([Guid.NewGuid(), Guid.NewGuid()]));

        (await Adaptador(mediador).AsignarAsync(ContratoId, CentroId, [MarcosId, AnaId])).Should().Be(ResultadoAsignacionTec.Hecho);

        var comando = mediador.Recibidos.Should().ContainSingle().Which.Should().BeOfType<AsignarTrabajadoresContratoAccesoCommand>().Which;
        comando.ContratoAccesoId.Should().Be(ContratoId);
        comando.CentroId.Should().Be(CentroId);
        comando.TrabajadorIds.Should().Equal(MarcosId, AnaId);
    }

    [Fact]
    public async Task El_adaptador_solo_da_Sin_permiso_por_la_cuenta_y_lo_demas_es_error()
    {
        (await Adaptador(new MediadorFijo(alAsignar: Result.Fallo<IReadOnlyList<Guid>>(AutorizacionLecturaAutoridad.SoloAdministrador)))
            .AsignarAsync(ContratoId, CentroId, [MarcosId])).Should().Be(ResultadoAsignacionTec.SinPermiso);
        (await Adaptador(new MediadorFijo(alAsignar: Result.Fallo<IReadOnlyList<Guid>>(DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia)))
            .AsignarAsync(ContratoId, CentroId, [MarcosId])).Should().Be(ResultadoAsignacionTec.SinPermiso);
        (await Adaptador(new MediadorFijo(alAsignar: Result.Fallo<IReadOnlyList<Guid>>(Error.Crear("Otro.Fallo", "x"))))
            .AsignarAsync(ContratoId, CentroId, [MarcosId])).Should().Be(ResultadoAsignacionTec.Error);
    }

    private AsignacionesContratoTenantTecConBackend Adaptador(IMediator mediador) =>
        new(mediador, Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>());

    private sealed class ContratosFijos(IReadOnlyList<ClienteContratosTec> datos) : IContratosAccesoTenantTec
    {
        public Task<PanoramaContratosTec?> ObtenerAsync(CancellationToken ct = default) =>
            Task.FromResult<PanoramaContratosTec?>(new PanoramaContratosTec(datos, TieneCuentaPropiaAdministradora: true));

        public Task<RespuestaDecisionTec> ConfirmarClienteAsync(Guid tenantTceId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<RespuestaDecisionTec> AceptarContratoAsync(Guid contratoAccesoId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    /// <summary>Responde a la Query y al Command con lo que se le dio y guarda lo que recibió. Ninguna otra petición se espera.</summary>
    private sealed class MediadorFijo(AsignacionesContratoTecDto? detalle = null, Result<IReadOnlyList<Guid>>? alAsignar = null) : IMediator
    {
        public List<object> Recibidos { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Recibidos.Add(request);
            object? respuesta = request switch
            {
                ObtenerAsignacionesContratoTecQuery => detalle,
                AsignarTrabajadoresContratoAccesoCommand => alAsignar,
                _ => throw new InvalidOperationException($"Petición inesperada: {request.GetType().Name}"),
            };
            return Task.FromResult((TResponse)respuesta!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => throw new NotSupportedException();
    }
}
