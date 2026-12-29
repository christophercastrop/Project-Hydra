using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadoresContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAsignacionesContratoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Contrato de acceso de la Empresa contratista con «Asignar Trabajadores» (maqueta «Acceso a Centros · confirmar, asignar y
/// emitir», tableros 2.1, 2.2 y 2.4): un test por elemento y por estado de la página y del drawer.
/// </summary>
public sealed partial class InboundAsignacionesContratoTecTests : BunitContext
{
    private static readonly Guid ContratoId = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid CentroId = Guid.Parse("dddddddd-0000-0000-0000-000000000001");
    private static readonly Guid AsignacionConfirmadaId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001");
    private static readonly Guid AsignacionPendienteId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000002");
    private static readonly Guid LuciaId = Guid.Parse("ffffffff-0000-0000-0000-000000000001");
    private static readonly Guid MarcosId = Guid.Parse("ffffffff-0000-0000-0000-000000000002");
    private static readonly Guid AnaId = Guid.Parse("ffffffff-0000-0000-0000-000000000003");
    private readonly Email.RegistroQueCapturaTodo<DetalleContratoAccesoTec> _registro = new();

    public InboundAsignacionesContratoTecTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddSingleton(TimeProvider.System);
        Services.AddSingleton<ILogger<DetalleContratoAccesoTec>>(_registro);
        Services.AddSingleton(new ToastService());
        Services.AddScoped<CaeManager.Web.Components.Workspace.ContextWorkspaceService>();
    }

    private static DetalleContratoTec Detalle(
        EstadoContratoTec estado = EstadoContratoTec.Activo,
        IReadOnlyList<TrabajadorAsignableTec>? trabajadores = null,
        string? empresa = "Montajes Norte S.L.",
        IReadOnlyList<AsignacionTec>? asignaciones = null,
        bool puedeAsignar = true) =>
        new(ContratoId, CentroId, "Fábrica Vigo Bouzas", "Conservas Rías Altas S.A.", empresa, estado,
            new DateOnly(2026, 12, 14), new DateOnly(2027, 12, 14),
            asignaciones ??
            [
                new AsignacionTec(AsignacionConfirmadaId, "Lucía Pérez Gil", "Soldadora", "****678Z", TipoDocumento: TipoDocumentoTrabajador.Dni, Confirmada: true),
                new AsignacionTec(AsignacionPendienteId, "Ana Ruiz Sanz", null, "****772D", TipoDocumento: TipoDocumentoTrabajador.Nie, Confirmada: false),
            ],
            trabajadores ??
            [
                new TrabajadorAsignableTec(LuciaId, "Lucía Pérez Gil", "Soldadora", YaAsignado: true),
                new TrabajadorAsignableTec(MarcosId, "Marcos Vidal Roca", "Electricista", YaAsignado: false),
                new TrabajadorAsignableTec(AnaId, "Ana Ruiz Sanz", null, YaAsignado: false),
            ],
            PuedeAsignar: puedeAsignar, Entrega: EstadoEntregaTec.LecturaVigente);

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
        public bool PuedeRetirar { get; set; } = true;
        public int VecesPuedeRetirar { get; private set; }
        public bool FallaAlComprobarAutoridad { get; set; }
        public Task<RespuestaRetiradaTec>? RetiradaRetenida { get; set; }
        public Task<bool>? AutoridadRetenida { get; set; }
        public RespuestaRetiradaTec RespuestaRetirada { get; set; } = new(ResultadoRetiradaTec.Hecho);
        public bool FallaAlRetirar { get; set; }

        /// <summary>Lo que lanza la retirada si no es la caída genérica: p. ej. una cancelación.</summary>
        public Exception? ExcepcionAlRetirar { get; set; }

        /// <summary>Lo que lee el servidor ahora: una prueba lo cambia con el diálogo abierto para simular otra persona.</summary>
        public DetalleContratoTec? Servidor { get; set; } = detalle;

        public Task<CotejoAsignacionTecDto?> CotejarAsync(Guid contratoId, Guid asignacionId, CancellationToken ct = default) =>
            Task.FromResult<CotejoAsignacionTecDto?>(contratoId == ContratoId && asignacionId == AsignacionConfirmadaId
                ? new(asignacionId, "Lucía Pérez Gil", "Talleres", TipoDocumentoTrabajador.Dni, "12345678Z") : null);

        /// <summary>Respuestas de las cargas, en orden de llegada de la petición; cuando se agotan, rige <see cref="CargaRetenida"/> o <see cref="Servidor"/>.</summary>
        public Queue<Task<DetalleContratoTec?>> Cargas { get; } = new();

        /// <summary>Se ejecuta al recibir la retirada, antes de responder: para que la relectura de después falle.</summary>
        public Action? AlRetirar { get; set; }
        public List<Guid> Retiradas { get; } = [];

        /// <summary>Lo que lee el servidor después de retirar: la relectura tiene que enseñarlo.</summary>
        public DetalleContratoTec? DetalleTrasRetirar { get; set; }

        public Task<bool> PuedeRetirarAsync(CancellationToken ct = default)
        {
            VecesPuedeRetirar++;
            if (FallaAlComprobarAutoridad)
                throw new InvalidOperationException("caída al comprobar la autoridad");
            return AutoridadRetenida ?? Task.FromResult(PuedeRetirar);
        }

        public Task<RespuestaRetiradaTec> RetirarAsync(AsignacionTec fila, CancellationToken ct = default)
        {
            Retiradas.Add(fila.AsignacionId);
            AlRetirar?.Invoke();
            if (ExcepcionAlRetirar is not null)
                throw ExcepcionAlRetirar;
            if (FallaAlRetirar)
                throw new InvalidOperationException("caída al retirar");
            return RetiradaRetenida ?? Task.FromResult(RespuestaRetirada);
        }

        public Task<DetalleContratoTec?> ObtenerAsync(Guid contratoAccesoId, AsignacionTec? aRetirar = null, CancellationToken ct = default)
        {
            VecesObtenido++;
            if (Cargas.TryDequeue(out var enCola))
                return enCola;
            if (CargaRetenida is { } retenida)
                return retenida;
            if (FallaAlCargar)
                throw new InvalidOperationException("caída");
            return Task.FromResult(Retiradas.Count > 0 && DetalleTrasRetirar is not null ? DetalleTrasRetirar : Servidor);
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

    private IRenderedComponent<DetalleContratoAccesoTec> Pintar(AsignacionesDoble doble, MediadorFijo? mediador = null)
    {
        Services.AddSingleton<IMediator>(mediador ?? new MediadorFijo());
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

    private static IRenderedComponent<Boton> Recargar(IRenderedComponent<DetalleContratoAccesoTec> cut) =>
        cut.FindComponents<Boton>().Single(b => b.Markup.Contains("aria-label=\"Volver a cargar\"", StringComparison.Ordinal));

    [Fact]
    public void La_Empresa_contratista_ve_a_quien_avisar_sin_enlace_de_edicion_y_la_recarga_retira_el_aviso()
    {
        var plan = new PlanDocumentalTecDto(ContratoId, "Centro", SituacionLecturaTec.Vigente, [])
        {
            SinDocumentosDeTrabajador = true,
        };
        var mediador = new MediadorFijo { Plan = plan };
        var cut = Pintar(new AsignacionesDoble(Detalle()), mediador);
        const string aviso = "[data-pieza=sin-documentos-trabajador]";
        cut.WaitForAssertion(() => cut.Find(aviso).TextContent.Should().Contain("Aptos hoy").And.Contain("Centro"));
        cut.Find(aviso).QuerySelectorAll("button, a").Should().BeEmpty();

        mediador.Plan = plan with { SinDocumentosDeTrabajador = false };
        Recargar(cut).Find("button").Click();
        cut.WaitForAssertion(() => cut.FindAll(aviso).Should().BeEmpty());
    }

    [Fact]
    public void Recargar_tras_una_confirmacion_externa_actualiza_la_fila_el_contador_y_las_acciones()
    {
        var detalle = Detalle();
        var doble = new AsignacionesDoble(detalle);
        var cut = Pintar(doble);
        cut.Find("[data-pendientes]").TextContent.Trim().Should().Be("1 pendiente de confirmar");
        cut.Find($"tr[data-asignacion='{AsignacionPendienteId}']").TextContent.Should().Contain("Pendiente de confirmar");

        doble.Servidor = Detalle(asignaciones: detalle.Asignaciones.Select(a => a with { Confirmada = true }).ToList(),
            puedeAsignar: false);
        doble.PuedeRetirar = false;
        Recargar(cut).Find("button").Click();

        cut.Find($"tr[data-asignacion='{AsignacionPendienteId}']").TextContent.Should().Contain("Asignado").And.NotContain("Pendiente de confirmar");
        cut.FindAll("[data-pendientes], .tarjeta-metrica").Should().BeEmpty();
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Contains("Asignar Trabajadores"));
        BotonRetirar(cut, AsignacionPendienteId).HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void Tras_perder_el_permiso_al_guardar_volver_a_cargar_el_contrato_deja_asignar_de_nuevo()
    {
        var doble = new AsignacionesDoble(Detalle()) { Resultado = ResultadoAsignacionTec.SinPermiso };
        var cut = Pintar(doble);
        void AbrirPanel() => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Asignar Trabajadores").Click();
        AbrirPanel();
        Marcar(cut, MarcosId);
        Primario(cut).Click();
        cut.FindAll("[data-sin-permiso]").Should().ContainSingle();
        cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Cerrar").Click();

        AbrirPanel();
        cut.FindAll("[data-sin-permiso]").Should().ContainSingle("nada ha vuelto a leer el contrato");
        cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Cerrar").Click();

        doble.Resultado = ResultadoAsignacionTec.Hecho;
        doble.Servidor = Detalle();
        Recargar(cut).Find("button").Click();
        AbrirPanel();
        cut.FindAll("[data-sin-permiso]").Should().BeEmpty();
        Marcar(cut, MarcosId);
        Primario(cut).Click();
        doble.Asignados.Should().HaveCount(2);
    }

    [Fact]
    public void Si_falla_la_recarga_manual_se_puede_reintentar()
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        doble.FallaAlCargar = true;
        Recargar(cut).Find("button").Click();
        cut.FindAll("table").Should().BeEmpty();

        doble.FallaAlCargar = false;
        cut.Find(".ct-error button").Click();

        doble.VecesObtenido.Should().Be(3);
        cut.FindAll("[data-asignacion]").Should().HaveCount(2);
    }

    [Fact]
    public async Task Una_doble_recarga_solo_relee_una_vez_y_bloquea_asignar_y_retirar_mientras_espera()
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        var retenida = new TaskCompletionSource<DetalleContratoTec?>();
        doble.CargaRetenida = retenida.Task;
        var recargar = Recargar(cut).Instance.OnClick;

        var primera = cut.InvokeAsync(() => recargar.InvokeAsync());
        var segunda = cut.InvokeAsync(() => recargar.InvokeAsync());
        cut.WaitForAssertion(() => Recargar(cut).Find("button").HasAttribute("disabled").Should().BeTrue());
        BotonRetirar(cut, AsignacionPendienteId).HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Asignar Trabajadores").HasAttribute("disabled").Should().BeTrue();

        retenida.SetResult(Detalle());
        await Task.WhenAll(primera, segunda);
        doble.VecesObtenido.Should().Be(2);
        Recargar(cut).Find("button").HasAttribute("disabled").Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_recarga_manual_no_interrumpe_el_dialogo_de_retirar_ni_el_de_asignar(bool retirar)
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        var recargar = Recargar(cut).Instance.OnClick;
        if (retirar)
            BotonRetirar(cut, AsignacionPendienteId).Click();
        else
            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Asignar Trabajadores").Click();

        Recargar(cut).Find("button").HasAttribute("disabled").Should().BeTrue();
        await cut.InvokeAsync(() => recargar.InvokeAsync());

        doble.VecesObtenido.Should().Be(1);
        cut.Find("[role=dialog]").TextContent.Should().Contain(retirar ? "Ana Ruiz Sanz" : "Asignar Trabajadores");
    }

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

        cut.Markup.Should().Contain("No se ha podido cargar el contrato de acceso");
        cut.FindAll("table").Should().BeEmpty();

        doble.FallaAlCargar = false;
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").Click();

        doble.VecesObtenido.Should().Be(2);
        cut.Find("table").Should().NotBeNull();
    }

    [Fact]
    public void En_catalan_el_error_de_la_ficha_es_singular_y_la_recarga_va_en_infinitivo()
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ca-ES");
            var cut = Pintar(new AsignacionesDoble(Detalle()) { FallaAlCargar = true });

            cut.Find(".ct-error").TextContent.Should().Contain("No s'ha pogut carregar el contracte d'accés");
            cut.Find(".ct-error button").TextContent.Trim().Should().Be("Tornar-ho a provar");
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void Cancelar_la_carga_activa_quita_el_esqueleto_y_permite_recargar()
    {
        var carga = new TaskCompletionSource<DetalleContratoTec?>();
        var doble = new AsignacionesDoble(Detalle());
        doble.Cargas.Enqueue(carga.Task);
        var cut = Pintar(doble);
        cut.Find("[aria-busy=true]").Should().NotBeNull();

        carga.SetCanceled();

        cut.WaitForAssertion(() => cut.Find(".ct-error").TextContent.Should().Contain("No se ha podido cargar el contrato de acceso"));
        _registro.Entradas.Should().ContainSingle().Which.Nivel.Should().Be(LogLevel.Information);
        cut.FindAll("[aria-busy=true]").Should().BeEmpty();
        cut.Find(".ct-error button").Click();
        cut.WaitForElement("table").Should().NotBeNull();
        doble.VecesObtenido.Should().Be(2);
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

    [Theory]
    [InlineData(EstadoContratoTec.Activo, true)]
    [InlineData(EstadoContratoTec.Finalizado, false)]
    public void El_vacio_de_asignaciones_solo_invita_a_asignar_si_se_puede(EstadoContratoTec estado, bool puede)
    {
        var cut = Pintar(new AsignacionesDoble(Detalle(estado, asignaciones: [], puedeAsignar: puede)));
        cut.FindAll(".ct-tabla, [data-pendientes], .tarjeta-metrica").Should().BeEmpty();
        cut.Find(".ct-lista").TextContent.Should().Contain("No hay Trabajadores asignados");
        cut.FindAll(".ct-lista button").Should().HaveCount(puede ? 1 : 0);
        if (puede)
        {
            cut.Find(".ct-lista button").Click();
            cut.Find("[role=dialog]").TextContent.Should().Contain("Asignar Trabajadores");
        }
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
    public void El_estado_cuenta_las_asignaciones_pendientes_de_confirmar()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle()));

        var linea = cut.Find("[data-pendientes]");
        linea.TextContent.Trim().Should().Be("1 pendiente de confirmar");
        linea.GetAttribute("title").Should().Be("No ocupan máximo hasta que se confirmen");
        Recargar(cut).Find("button svg").Should().NotBeNull();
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
    public void Solo_la_ficha_de_cotejo_abierta_contiene_el_documento_completo()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle()));
        cut.Markup.Should().NotContain("12345678Z");
        cut.Find($"tr[data-asignacion='{AsignacionConfirmadaId}'] .ct-cotejo").Click();
        cut.Find("[role=dialog]").TextContent.Should().Contain("DNI 12345678Z").And.Contain("Talleres");
        cut.Find("tbody").TextContent.Should().NotContain("12345678Z");
        cut.FindAll("[role=dialog] button").Last(b => b.TextContent.Trim() == "Cerrar").Click();
        cut.Markup.Should().NotContain("12345678Z");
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

        cut.FindAll("thead th").Select(th => th.TextContent.Trim()).Should().Equal("Trabajador", "Documento", "Empresa", "Asignación", "Acciones");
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

    // ---------- Retirar asignación (tablero 4) ----------

    private static readonly Guid AsignacionRechazadaId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000003");
    private const string AvisoSinAutoridadRetirar = "Solo el Administrador de Montajes Norte S.L., con su propia cuenta, puede retirar asignaciones.";

    private IReadOnlyList<ToastMensaje> Avisos => Services.GetRequiredService<ToastService>().Mensajes;

    private const string AvisoConfirmada = "Si Conservas Rías Altas S.A. podía leer sus documentos por este contrato, dejará de hacerlo. "
        + "Solo podrás volver a asignar a esta persona mientras el contrato admita asignaciones. "
        + "Será una asignación nueva y Conservas Rías Altas S.A. tendrá que confirmarla otra vez.";
    private const string AvisoPendiente = "Si Conservas Rías Altas S.A. tenía esta asignación por decidir, dejará de verla. "
        + "Solo podrás volver a asignar a esta persona mientras el contrato admita asignaciones.";

    private static IElement BotonRetirar(IRenderedComponent<DetalleContratoAccesoTec> cut, Guid asignacionId) =>
        cut.Find($"tr[data-asignacion='{asignacionId}'] .ct-acciones button");

    /// <summary>El destructivo del pie del diálogo (el último): «Retirar asignación», o «Retirando…» mientras trabaja.</summary>
    private static IElement Confirmar(IRenderedComponent<DetalleContratoAccesoTec> cut) =>
        cut.FindAll("[role=dialog] button").Last(b => b.TextContent.Trim() is "Retirar asignación" or "Retirando…");

    private IRenderedComponent<DetalleContratoAccesoTec> RetirarConfirmando(AsignacionesDoble doble, Guid asignacionId)
    {
        var cut = Pintar(doble);
        BotonRetirar(cut, asignacionId).Click();
        Confirmar(cut).Click();
        return cut;
    }

    [Fact]
    public void Cada_fila_Confirmada_o_Pendiente_ofrece_Retirar_asignacion_y_con_el_Trabajador_en_su_nombre_accesible()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle()));

        foreach (var (id, nombre) in new[] { (AsignacionConfirmadaId, "Lucía Pérez Gil"), (AsignacionPendienteId, "Ana Ruiz Sanz") })
        {
            var boton = BotonRetirar(cut, id);
            boton.TextContent.Trim().Should().Be("Retirar asignación");
            boton.GetAttribute("aria-label").Should().Be($"Retirar asignación de {nombre}");
            boton.HasAttribute("disabled").Should().BeFalse();
        }

        cut.FindAll("[data-sin-autoridad-retirar]").Should().BeEmpty();
        cut.FindAll("[role=dialog]").Should().BeEmpty("hasta pulsar no hay diálogo");
    }

    [Fact]
    public void El_dialogo_de_una_asignacion_Confirmada_avisa_de_que_el_Cliente_deja_de_leer()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle()));

        BotonRetirar(cut, AsignacionConfirmadaId).Click();

        var dialogo = cut.Find("[role=dialog]");
        dialogo.QuerySelector(".modal-sobretitulo")!.TextContent.Should().Be("Asignación confirmada");
        dialogo.QuerySelector("h2")!.TextContent.Should().Be("¿Retirar a Lucía Pérez Gil de este contrato?");
        cut.Find("[data-retirar-confirmada] span").TextContent.Should().Be(AvisoConfirmada);
        cut.FindAll("[data-retirar-pendiente]").Should().BeEmpty();
        dialogo.QuerySelectorAll("dt").Select(d => d.TextContent).Should().Equal("Contrato", "Cliente");
        dialogo.QuerySelectorAll("dd").Select(d => d.TextContent).Should().Equal("Fábrica Vigo Bouzas", "Conservas Rías Altas S.A.");
        dialogo.QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Should().Contain(new[] { "Cancelar", "Retirar asignación" });
        dialogo.QuerySelectorAll("input, textarea, select").Should().BeEmpty("retirar no pide ni motivo ni fecha");
    }

    [Fact]
    public void El_dialogo_de_una_Pendiente_no_presupone_que_el_Cliente_empresarial_la_vea()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle()));

        BotonRetirar(cut, AsignacionPendienteId).Click();

        var dialogo = cut.Find("[role=dialog]");
        dialogo.QuerySelector(".modal-sobretitulo")!.TextContent.Should().Be("Pendiente de confirmar");
        dialogo.QuerySelector("h2")!.TextContent.Should().Be("¿Retirar a Ana Ruiz Sanz de este contrato?");
        cut.Find("[data-retirar-pendiente] span").TextContent.Should().Be(AvisoPendiente);
        cut.FindAll("[data-retirar-confirmada]").Should().BeEmpty();
        dialogo.QuerySelectorAll("dt").Select(d => d.TextContent).Should().Equal("Contrato");
        dialogo.TextContent.Should().NotContain("dejará de leer");
    }

    [Fact]
    public void Cancelar_cierra_el_dialogo_sin_retirar_ni_volver_a_leer()
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionConfirmadaId).Click();

        cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Cancelar").Click();

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        doble.Retiradas.Should().BeEmpty();
        doble.VecesObtenido.Should().Be(1);
        Avisos.Should().BeEmpty();
    }

    [Fact]
    public void La_relectura_previa_a_retirar_una_asignacion_sin_cambios_omite_la_consulta_de_entrega()
    {
        var dto = new AsignacionesContratoTecDto(ContratoId, CentroId, null, "Conservas Rías Altas S.A.", null, "Activo",
            new DateOnly(2026, 12, 14), null,
            [new AsignacionContratoTecDto(AsignacionPendienteId, AnaId, "Ana", "Ruiz Sanz", null, "****772D", TipoDocumento: TipoDocumentoTrabajador.Nie, Confirmada: false)],
            [], PuedeAsignar: true);
        var mediador = new MediadorFijo(detalle: dto, alRetirar: Result.Exito());
        Services.AddSingleton<IMediator>(mediador);
        Services.AddScoped<IAsignacionesContratoTenantTec, AsignacionesContratoTenantTecConBackend>();
        var cut = Render<DetalleContratoAccesoTec>(p => p.Add(c => c.ContratoAccesoId, ContratoId));

        BotonRetirar(cut, AsignacionPendienteId).Click();
        Confirmar(cut).Click();

        mediador.Recibidos.Select(p => p.GetType()).Should().Equal(
            typeof(ObtenerAsignacionesContratoTecQuery), typeof(ObtenerQuienLeeQuery), typeof(ObtenerPlanDocumentalTecQuery),
            typeof(ObtenerAsignacionesContratoTecQuery), typeof(RetirarTrabajadorContratoAccesoCommand),
            typeof(ObtenerAsignacionesContratoTecQuery), typeof(ObtenerQuienLeeQuery), typeof(ObtenerPlanDocumentalTecQuery));
        mediador.Recibidos.OfType<RetirarTrabajadorContratoAccesoCommand>().Should().Equal(
            new RetirarTrabajadorContratoAccesoCommand(AsignacionPendienteId, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar));
    }

    [Fact]
    public void Si_cambia_la_confirmacion_antes_de_retirar_el_drawer_muestra_el_aviso_de_entrega_releido()
    {
        var pendiente = new AsignacionContratoTecDto(AsignacionPendienteId, AnaId, "Ana", "Ruiz Sanz", null, "****772D", TipoDocumento: TipoDocumentoTrabajador.Nie, Confirmada: false);
        var dto = new AsignacionesContratoTecDto(ContratoId, CentroId, null, "Conservas Rías Altas S.A.", null, "Activo",
            new DateOnly(2026, 12, 14), null, [pendiente],
            [new TrabajadorAsignableTecDto(MarcosId, "Marcos", "Vidal Roca", null, YaAsignado: false)], PuedeAsignar: true);
        var mediador = new MediadorFijo(detalle: dto, quienLee: LecturaParaEntregaTec.Panorama(ContratoId, EstadoLecturaTenantTce.Lee));
        Services.AddSingleton<IMediator>(mediador);
        Services.AddScoped<IAsignacionesContratoTenantTec, AsignacionesContratoTenantTecConBackend>();
        var cut = Render<DetalleContratoAccesoTec>(p => p.Add(c => c.ContratoAccesoId, ContratoId));
        cut.FindComponent<AsignarTrabajadoresDrawer>().Instance.Detalle.Entrega.Should().Be(EstadoEntregaTec.LecturaVigente);
        BotonRetirar(cut, AsignacionPendienteId).Click();

        mediador.Detalle = dto with { Asignaciones = [pendiente with { Confirmada = true }] };
        mediador.QuienLee = LecturaParaEntregaTec.Panorama(ContratoId, EstadoLecturaTenantTce.RevocadaPorTi);
        Confirmar(cut).Click();

        mediador.Recibidos.Select(p => p.GetType()).Should().Equal(
            typeof(ObtenerAsignacionesContratoTecQuery), typeof(ObtenerQuienLeeQuery), typeof(ObtenerPlanDocumentalTecQuery),
            typeof(ObtenerAsignacionesContratoTecQuery), typeof(ObtenerQuienLeeQuery), typeof(ObtenerPlanDocumentalTecQuery));
        cut.Find("[data-retirar-cambio]").Should().NotBeNull();
        cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Cancelar").Click();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Asignar Trabajadores").Click();
        cut.Find(".atd-aviso-info").TextContent.Should().Contain("Ahora mismo no se entregan ni se validan.");
    }

    [Fact]
    public void Retirar_una_Confirmada_manda_esa_asignacion_avisa_al_Cliente_y_la_tabla_refleja_la_relectura()
    {
        var restante = Detalle(asignaciones: [new AsignacionTec(AsignacionPendienteId, "Ana Ruiz Sanz", null, "****772D", TipoDocumento: TipoDocumentoTrabajador.Nie, Confirmada: false)]);
        var doble = new AsignacionesDoble(Detalle()) { DetalleTrasRetirar = restante };

        var cut = RetirarConfirmando(doble, AsignacionConfirmadaId);

        doble.Retiradas.Should().Equal(AsignacionConfirmadaId);
        doble.VecesObtenido.Should().Be(3, "carga inicial, relectura antes de enviar y relectura después de retirar");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.FindAll("[data-asignacion]").Should().ContainSingle().Which.GetAttribute("data-asignacion").Should().Be(AsignacionPendienteId.ToString());
        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m => m.Tono == TonoToast.Exito
            && m.Mensaje == "Has retirado a Lucía Pérez Gil de este contrato. Conservas Rías Altas S.A. ya no lee sus documentos por él.");
    }

    [Fact]
    public void Retirar_una_Pendiente_manda_esa_asignacion_y_su_aviso_no_habla_de_lectura()
    {
        var doble = new AsignacionesDoble(Detalle());

        RetirarConfirmando(doble, AsignacionPendienteId);

        doble.Retiradas.Should().Equal(AsignacionPendienteId);
        doble.VecesObtenido.Should().Be(3);
        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m => m.Tono == TonoToast.Exito
            && m.Mensaje == "Has retirado a Ana Ruiz Sanz de este contrato.");
    }

    /// <summary>La relectura falla después de retirar: la tabla da paso al error de carga, pero el resultado no se pierde.</summary>
    [Fact]
    public void Si_la_relectura_falla_tras_retirar_el_aviso_de_exito_se_conserva()
    {
        var doble = new AsignacionesDoble(Detalle());
        doble.AlRetirar = () => doble.FallaAlCargar = true;

        var cut = RetirarConfirmando(doble, AsignacionConfirmadaId);

        cut.Markup.Should().Contain("No se ha podido cargar el contrato de acceso");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m => m.Tono == TonoToast.Exito
            && m.Mensaje.StartsWith("Has retirado a Lucía Pérez Gil de este contrato."));
    }

    [Fact]
    public void Si_la_relectura_falla_tras_un_fallo_definitivo_el_aviso_del_fallo_se_conserva()
    {
        var doble = new AsignacionesDoble(Detalle()) { RespuestaRetirada = new RespuestaRetiradaTec(ResultadoRetiradaTec.NoEncontrada) };
        doble.AlRetirar = () => doble.FallaAlCargar = true;

        var cut = RetirarConfirmando(doble, AsignacionConfirmadaId);

        cut.Markup.Should().Contain("No se ha podido cargar el contrato de acceso");
        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m => m.Tono == TonoToast.Error
            && m.Mensaje == "No encontramos esta asignación. No se ha cambiado nada. Actualiza la página.");
    }

    [Fact]
    public async Task Cancelar_la_relectura_posterior_conserva_el_exito_y_permite_recargar()
    {
        var posterior = new TaskCompletionSource<DetalleContratoTec?>();
        var doble = new AsignacionesDoble(Detalle());
        doble.AlRetirar = () => doble.Cargas.Enqueue(posterior.Task);
        // Esperar aquí el clic de confirmación impediría cancelar la relectura que lo mantiene pendiente.
        var cut = RetirarConfirmando(doble, AsignacionConfirmadaId);
        doble.VecesObtenido.Should().Be(3);

        posterior.SetCanceled();

        cut.WaitForAssertion(() => cut.Find(".ct-error").TextContent.Should().Contain("No se ha podido cargar el contrato de acceso"));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m => m.Tono == TonoToast.Exito
            && m.Mensaje.StartsWith("Has retirado a Lucía Pérez Gil de este contrato."));
        await cut.Find(".ct-error button").ClickAsync(new());
        BotonRetirar(cut, AsignacionPendienteId).HasAttribute("disabled").Should().BeFalse();
        doble.Retiradas.Should().Equal(AsignacionConfirmadaId);
    }

    [Fact]
    public void Mientras_retira_el_dialogo_dice_Retirando_bloquea_los_botones_y_no_se_puede_cerrar()
    {
        var retenida = new TaskCompletionSource<RespuestaRetiradaTec>();
        var cut = Pintar(new AsignacionesDoble(Detalle()) { RetiradaRetenida = retenida.Task });
        BotonRetirar(cut, AsignacionConfirmadaId).Click();

        Confirmar(cut).Click();

        var dialogo = cut.Find("[role=dialog]");
        dialogo.QuerySelector("[role=status]")!.TextContent.Should().Be("Retirando la asignación…");
        var botones = dialogo.QuerySelectorAll("button").ToList();
        botones.Select(b => b.TextContent.Trim()).Should().Equal("Cancelar", "Retirando…");
        botones.Should().OnlyContain(b => b.HasAttribute("disabled"));
        cut.FindAll("[data-retirar-confirmada]").Should().BeEmpty();
        cut.FindAll(".modal-cerrar").Should().BeEmpty("sin la X mientras trabaja");
        BotonRetirar(cut, AsignacionPendienteId).HasAttribute("disabled").Should().BeTrue("tampoco se abre otro mientras tanto");

        retenida.SetResult(new RespuestaRetiradaTec(ResultadoRetiradaTec.Hecho));
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
    }

    [Fact]
    public void Un_doble_clic_en_el_boton_de_confirmar_retira_una_sola_vez()
    {
        var retenida = new TaskCompletionSource<RespuestaRetiradaTec>();
        var doble = new AsignacionesDoble(Detalle()) { RetiradaRetenida = retenida.Task };
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionConfirmadaId).Click();

        var confirmar = Confirmar(cut);
        confirmar.Click();
        confirmar.Click();
        retenida.SetResult(new RespuestaRetiradaTec(ResultadoRetiradaTec.Hecho));

        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
        doble.Retiradas.Should().ContainSingle();
        Avisos.Should().ContainSingle();
    }

    /// <summary>La guarda de la propia página, sin pasar por el botón: dos confirmaciones seguidas antes de que acabe la primera.</summary>
    [Fact]
    public async Task Dos_confirmaciones_seguidas_que_no_pasan_por_el_boton_retiran_una_sola_vez()
    {
        var retenida = new TaskCompletionSource<RespuestaRetiradaTec>();
        var doble = new AsignacionesDoble(Detalle()) { RetiradaRetenida = retenida.Task };
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionConfirmadaId).Click();
        var dialogo = cut.FindComponent<RetirarAsignacionDialogo>();

        var primera = cut.InvokeAsync(() => dialogo.Instance.OnConfirmar.InvokeAsync());
        var segunda = cut.InvokeAsync(() => dialogo.Instance.OnConfirmar.InvokeAsync());
        retenida.SetResult(new RespuestaRetiradaTec(ResultadoRetiradaTec.Hecho));
        await Task.WhenAll(primera, segunda);

        doble.Retiradas.Should().ContainSingle();
        Avisos.Should().ContainSingle();
    }

    [Fact]
    public async Task Dos_confirmaciones_con_la_relectura_previa_retenida_solo_releen_una_vez_antes_de_enviar()
    {
        var previa = new TaskCompletionSource<DetalleContratoTec?>();
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionConfirmadaId).Click();
        doble.Cargas.Enqueue(previa.Task);
        var confirmar = cut.FindComponent<RetirarAsignacionDialogo>().Instance.OnConfirmar;

        var primera = cut.InvokeAsync(() => confirmar.InvokeAsync());
        var segunda = cut.InvokeAsync(() => confirmar.InvokeAsync());

        doble.VecesObtenido.Should().Be(2, "solo la carga inicial y una comprobación previa");
        doble.Retiradas.Should().BeEmpty();
        Confirmar(cut).HasAttribute("disabled").Should().BeTrue();
        previa.SetResult(Detalle());
        await Task.WhenAll(primera, segunda);
        doble.VecesObtenido.Should().Be(3);
        doble.Retiradas.Should().Equal(AsignacionConfirmadaId);
        Avisos.Should().ContainSingle();
    }

    [Fact]
    public async Task La_confirmacion_de_una_apertura_anterior_no_vale_al_reabrir_la_misma_fila()
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionConfirmadaId).Click();
        var anterior = cut.FindComponent<RetirarAsignacionDialogo>().Instance.OnConfirmar;
        cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Cancelar").Click();
        BotonRetirar(cut, AsignacionConfirmadaId).Click();

        await cut.InvokeAsync(() => anterior.InvokeAsync());

        doble.VecesObtenido.Should().Be(1);
        doble.Retiradas.Should().BeEmpty();
        Confirmar(cut).Click();
        doble.Retiradas.Should().Equal(AsignacionConfirmadaId);
    }

    [Fact]
    public void La_tabla_identifica_la_Empresa_empleadora_y_distingue_el_pasaporte()
    {
        var detalle = Detalle(asignaciones:
        [
            new AsignacionTec(AsignacionConfirmadaId, "Lucía Pérez Gil", "Soldadora", "****4567",
                TipoDocumentoTrabajador.Pasaporte, Confirmada: true, Empresa: "Montajes Sur S.L."),
        ]);
        var cut = Pintar(new AsignacionesDoble(detalle));

        var fila = cut.Find($"tr[data-asignacion='{AsignacionConfirmadaId}']");
        fila.QuerySelector("[data-empresa]")!.TextContent.Should().Be("Montajes Sur S.L.");
        fila.TextContent.Should().Contain("Pasaporte ****4567").And.NotContain("DNI");
        cut.FindAll("th").Select(th => th.TextContent).Should().Contain("Empresa");
    }

    [Fact]
    public async Task El_adaptador_traslada_el_rechazo_con_su_fecha()
    {
        var dto = new AsignacionesContratoTecDto(ContratoId, CentroId, null, "Conservas Rías Altas S.A.", null, "Activo",
            new DateOnly(2026, 12, 14), null,
            [new AsignacionContratoTecDto(AsignacionRechazadaId, AnaId, "Ana", "Ruiz Sanz", null, "****772D", TipoDocumentoTrabajador.Nie,
                Confirmada: false, Rechazada: true, RechazadaEl: new DateOnly(2026, 12, 5))],
            [], PuedeAsignar: false);

        var detalle = await Adaptador(new MediadorFijo(detalle: dto)).ObtenerAsync(ContratoId);

        var fila = detalle!.Asignaciones.Should().ContainSingle().Which;
        (fila.Rechazada, fila.RechazadaEl, fila.Confirmada).Should().Be((true, new DateOnly(2026, 12, 5), false));
    }

    [Fact]
    public void Una_asignacion_Rechazada_no_ofrece_retirar_y_dice_como_volver_a_incluirla()
    {
        var rechazada = new AsignacionTec(AsignacionRechazadaId, "Carmen Viñas Lahoz", "Montadora", "****305P", TipoDocumento: TipoDocumentoTrabajador.Dni,
            Confirmada: false, Rechazada: true, RechazadaEl: new DateOnly(2026, 12, 5));
        var detalle = Detalle(asignaciones:
        [
            new AsignacionTec(AsignacionConfirmadaId, "Lucía Pérez Gil", "Soldadora", "****678Z", TipoDocumento: TipoDocumentoTrabajador.Dni, Confirmada: true),
            rechazada,
        ]);
        var cut = Pintar(new AsignacionesDoble(detalle));

        var fila = cut.Find($"tr[data-asignacion='{AsignacionRechazadaId}']");
        fila.QuerySelectorAll("button").Should().BeEmpty("a una Rechazada no se le ofrece retirar");
        fila.QuerySelector("[data-rechazada-sin-accion]")!.TextContent.Should().Be("Para volver a incluirla, asígnala de nuevo");
        fila.QuerySelector(".badge")!.TextContent.Should().Contain("Rechazada");
        fila.TextContent.Should().Contain("Rechazada el 05/12/2026");
        BotonRetirar(cut, AsignacionConfirmadaId).TextContent.Trim().Should().Be("Retirar asignación");
        cut.FindAll("[data-pendientes], .tarjeta-metrica").Should().BeEmpty(
            "una Rechazada no está pendiente de confirmar");
        cut.FindAll("[data-sin-autoridad-retirar]").Should().BeEmpty("con solo una Rechazada no hay nada que explicar");
    }

    [Theory]
    [InlineData(false, EstadoContratoTec.Activo)]
    [InlineData(false, EstadoContratoTec.Finalizado)]
    [InlineData(true, EstadoContratoTec.PendienteDeAceptar)]
    public void Sin_poder_asignar_una_Rechazada_no_recomienda_volver_a_asignarla(bool puedeAsignar, EstadoContratoTec estado)
    {
        var cut = Pintar(new AsignacionesDoble(Detalle(estado, asignaciones: [Ana(rechazada: true)], puedeAsignar: puedeAsignar)));

        var fila = cut.Find($"tr[data-asignacion='{AsignacionPendienteId}']");
        fila.QuerySelector(".badge")!.TextContent.Should().Contain("Rechazada");
        fila.QuerySelector("[data-rechazada-sin-accion]").Should().BeNull();
        fila.TextContent.Should().NotContain("asígnala de nuevo");
    }

    private const string RechazoSinRecomendacion =
        "Conservas Rías Altas S.A. ha rechazado esta asignación mientras la revisabas, así que no se ha enviado la retirada. "
        + "No se ha cambiado nada.";

    [Theory]
    [InlineData(false, EstadoContratoTec.Activo)]
    [InlineData(true, EstadoContratoTec.Finalizado)]
    public void Si_al_releer_ya_no_se_puede_asignar_el_aviso_de_rechazo_no_lo_recomienda(bool puedeAsignar, EstadoContratoTec estado)
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionPendienteId).Click();
        doble.Servidor = Detalle(estado, asignaciones: [Lucia(), Ana(rechazada: true)], puedeAsignar: puedeAsignar);

        Confirmar(cut).Click();

        doble.Retiradas.Should().BeEmpty();
        Avisos.Should().ContainSingle().Which.Mensaje.Should().Be(RechazoSinRecomendacion);
    }

    [Theory]
    [InlineData(true, EstadoContratoTec.Finalizado)]
    [InlineData(false, EstadoContratoTec.Activo)]
    public void La_recomendacion_del_aviso_de_rechazo_la_decide_lo_que_queda_a_la_vista(bool puedeAsignar, EstadoContratoTec estado)
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionPendienteId).Click();
        // La comprobación previa aún ve que se puede asignar; la recarga ya no.
        doble.Cargas.Enqueue(Task.FromResult<DetalleContratoTec?>(Detalle(asignaciones: [Lucia(), Ana(rechazada: true)])));
        doble.Servidor = Detalle(estado, asignaciones: [Lucia(), Ana(rechazada: true)], puedeAsignar: puedeAsignar);

        Confirmar(cut).Click();

        Avisos.Should().ContainSingle().Which.Mensaje.Should().Be(RechazoSinRecomendacion);
    }

    [Fact]
    public void Si_al_releer_ya_la_han_vuelto_a_asignar_el_aviso_de_rechazo_no_recomienda_asignarla()
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionPendienteId).Click();
        doble.Cargas.Enqueue(Task.FromResult<DetalleContratoTec?>(Detalle(asignaciones: [Lucia(), Ana(rechazada: true)])));
        var nueva = new AsignacionTec(Guid.NewGuid(), "Ana Ruiz Sanz", null, "****772D", TipoDocumento: TipoDocumentoTrabajador.Nie, Confirmada: false);
        // Queda a la vista el rechazo de otra persona: no basta con que haya alguno.
        var otra = new AsignacionTec(AsignacionRechazadaId, "Carmen Viñas Lahoz", "Montadora", "****305P", TipoDocumento: TipoDocumentoTrabajador.Dni,
            Confirmada: false, Rechazada: true, RechazadaEl: new DateOnly(2026, 12, 5));
        doble.Servidor = Detalle(asignaciones: [Lucia(), nueva, otra]);

        Confirmar(cut).Click();

        doble.Retiradas.Should().BeEmpty();
        Avisos.Should().ContainSingle().Which.Mensaje.Should().Be(RechazoSinRecomendacion);
    }

    [Fact]
    public void Si_se_cambia_de_contrato_mientras_se_relee_el_aviso_de_rechazo_dice_de_donde_viene()
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionPendienteId).Click();
        var relectura = new TaskCompletionSource<DetalleContratoTec?>();
        doble.Cargas.Enqueue(Task.FromResult<DetalleContratoTec?>(Detalle(asignaciones: [Lucia(), Ana(rechazada: true)])));
        doble.Cargas.Enqueue(relectura.Task);
        Confirmar(cut).Click();

        doble.Servidor = OtroContrato();
        cut.Render(p => p.Add(c => c.ContratoAccesoId, OtroContratoId));
        relectura.SetResult(Detalle(asignaciones: [Lucia(), Ana(rechazada: true)]));

        cut.WaitForAssertion(() => Avisos.Should().ContainSingle().Which.Mensaje.Should().Be(
            "Ana Ruiz Sanz · Fábrica Vigo Bouzas — " + RechazoSinRecomendacion));
    }

    [Fact]
    public void Durante_la_recarga_una_Rechazada_no_recomienda_volver_a_asignarla()
    {
        var doble = new AsignacionesDoble(Detalle(asignaciones: [Ana(rechazada: true)]));
        var cut = Pintar(doble);
        cut.FindAll("[data-rechazada-sin-accion]").Should().ContainSingle();
        doble.CargaRetenida = new TaskCompletionSource<DetalleContratoTec?>().Task;

        Recargar(cut).Find("button").Click();

        cut.Find($"tr[data-asignacion='{AsignacionPendienteId}']").QuerySelector("[data-rechazada-sin-accion]").Should().BeNull();
    }

    [Fact]
    public void Con_solo_una_Rechazada_la_lista_no_la_presenta_como_Trabajador_asignado()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle(asignaciones: [Ana(rechazada: true)])));

        cut.Find("section.ct-lista").GetAttribute("aria-label").Should().Be("Asignaciones de Trabajadores al contrato");
    }

    [Fact]
    public void Quien_no_tiene_autoridad_ve_Retirar_deshabilitado_con_el_motivo_escrito_y_no_abre_el_dialogo()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle(puedeAsignar: false)) { PuedeRetirar = false });

        var motivo = cut.Find("[data-sin-autoridad-retirar]");
        motivo.TextContent.Should().Contain(AvisoSinAutoridadRetirar);
        foreach (var id in new[] { AsignacionConfirmadaId, AsignacionPendienteId })
        {
            var boton = BotonRetirar(cut, id);
            boton.HasAttribute("disabled").Should().BeTrue("deshabilitado, no oculto");
            boton.GetAttribute("aria-describedby").Should().Be(motivo.Id);
            boton.Click();
        }

        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public void Sin_nombre_de_Empresa_el_motivo_habla_de_tu_Empresa_contratista()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle(empresa: null, puedeAsignar: false)) { PuedeRetirar = false });

        cut.Find("[data-sin-autoridad-retirar]").TextContent.Should().Contain(
            "Solo el Administrador de tu Empresa contratista, con su propia cuenta, puede retirar asignaciones.");
    }

    /// <summary>
    /// Retirar no depende de que el contrato admita asignaciones: con el contrato Finalizado y sin la acción de asignar, quien tiene
    /// autoridad puede retirar. La autoridad para retirar no es <see cref="DetalleContratoTec.PuedeAsignar"/>.
    /// </summary>
    [Fact]
    public void Con_el_contrato_ya_no_vigente_se_puede_retirar()
    {
        var doble = new AsignacionesDoble(Detalle(EstadoContratoTec.Finalizado, puedeAsignar: false));

        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionConfirmadaId).HasAttribute("disabled").Should().BeFalse();
        cut.FindAll("[data-sin-autoridad-retirar]").Should().BeEmpty();
        BotonRetirar(cut, AsignacionConfirmadaId).Click();
        Confirmar(cut).Click();

        doble.Retiradas.Should().Equal(AsignacionConfirmadaId);
    }

    /// <summary>
    /// La autoridad de asignar es la misma de retirar (<c>AutoridadDecisionTenantTec</c>): con <c>PuedeAsignar</c> verdadero ya está
    /// comprobada y la consulta auxiliar, que reconstruye todo el panorama documental, no hace falta ni se hace.
    /// </summary>
    [Fact]
    public void Con_PuedeAsignar_la_autoridad_ya_esta_comprobada_y_no_se_consulta_otra_vez()
    {
        var doble = new AsignacionesDoble(Detalle(puedeAsignar: true)) { PuedeRetirar = false };

        var cut = Pintar(doble);

        BotonRetirar(cut, AsignacionConfirmadaId).HasAttribute("disabled").Should().BeFalse();
        cut.FindAll("[data-sin-autoridad-retirar]").Should().BeEmpty();
        doble.VecesPuedeRetirar.Should().Be(0);
    }

    [Fact]
    public void Sin_PuedeAsignar_la_autoridad_se_consulta_y_si_es_negativa_Retirar_sigue_deshabilitado()
    {
        var doble = new AsignacionesDoble(Detalle(puedeAsignar: false)) { PuedeRetirar = false };

        var cut = Pintar(doble);

        BotonRetirar(cut, AsignacionConfirmadaId).HasAttribute("disabled").Should().BeTrue();
        doble.VecesPuedeRetirar.Should().Be(1);
    }

    /// <summary>Un fallo de la consulta auxiliar no inutiliza un detalle bien leído: la ficha sigue, retirar se deshabilita y se explica.</summary>
    [Fact]
    public void Si_falla_la_consulta_auxiliar_de_autoridad_la_ficha_se_conserva_y_retirar_queda_deshabilitado_con_explicacion()
    {
        var doble = new AsignacionesDoble(Detalle(puedeAsignar: false)) { FallaAlComprobarAutoridad = true };

        var cut = Pintar(doble);

        _registro.Entradas.Should().ContainSingle().Which.Nivel.Should().Be(LogLevel.Error);
        cut.FindAll(".ct-error").Should().BeEmpty("el detalle se leyó bien");
        cut.Markup.Should().NotContain("No se ha podido cargar el contrato de acceso");
        cut.Find("h1").TextContent.Should().Contain("Fábrica Vigo Bouzas");
        cut.FindAll("[data-asignacion]").Should().HaveCount(2);
        var motivo = cut.Find("[data-sin-autoridad-retirar]");
        motivo.TextContent.Should().Contain("No hemos podido comprobar si puedes retirar asignaciones. Recarga la página para volver a intentarlo.");
        motivo.TextContent.Should().NotContain("Solo el Administrador");
        foreach (var id in new[] { AsignacionConfirmadaId, AsignacionPendienteId })
        {
            var boton = BotonRetirar(cut, id);
            boton.HasAttribute("disabled").Should().BeTrue();
            boton.GetAttribute("aria-describedby").Should().Be(motivo.Id);
        }
    }

    [Fact]
    public void Cancelar_la_consulta_auxiliar_conserva_la_ficha_y_no_habilita_retirar()
    {
        var autoridad = new TaskCompletionSource<bool>();
        var doble = new AsignacionesDoble(Detalle(puedeAsignar: false)) { AutoridadRetenida = autoridad.Task };
        var cut = Pintar(doble);
        doble.VecesPuedeRetirar.Should().Be(1);

        autoridad.SetCanceled();

        cut.WaitForAssertion(() => cut.Find("[data-sin-autoridad-retirar] span").TextContent.Should()
            .Be("No hemos podido comprobar si puedes retirar asignaciones. Recarga la página para volver a intentarlo."));
        _registro.Entradas.Should().ContainSingle().Which.Nivel.Should().Be(LogLevel.Information);
        cut.FindAll("[data-asignacion]").Should().HaveCount(2);
        BotonRetirar(cut, AsignacionConfirmadaId).HasAttribute("disabled").Should().BeTrue();
        doble.AutoridadRetenida = null;
        cut.Render(p => p.Add(c => c.ContratoAccesoId, ContratoId));
        BotonRetirar(cut, AsignacionConfirmadaId).HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public void Con_solo_Rechazadas_y_sin_autoridad_no_hay_nada_que_explicar_y_no_sale_el_aviso()
    {
        var rechazada = new AsignacionTec(AsignacionRechazadaId, "Carmen Viñas Lahoz", "Montadora", "****305P", TipoDocumento: TipoDocumentoTrabajador.Dni,
            Confirmada: false, Rechazada: true, RechazadaEl: new DateOnly(2026, 12, 5));
        var cut = Pintar(new AsignacionesDoble(Detalle(puedeAsignar: false, asignaciones: [rechazada])) { PuedeRetirar = false });

        cut.FindAll("[data-asignacion]").Should().ContainSingle();
        cut.FindAll("[data-sin-autoridad-retirar]").Should().BeEmpty("la única fila es Rechazada: no tiene acción de retirar que explicar");
    }

    [Fact]
    public void Si_el_estado_cambia_despues_de_la_ultima_lectura_avisa_y_recarga_sin_reintentar()
    {
        var doble = new AsignacionesDoble(Detalle()) { RespuestaRetirada = new RespuestaRetiradaTec(ResultadoRetiradaTec.EstadoCambiado) };

        var cut = RetirarConfirmando(doble, AsignacionPendienteId);

        Avisos.Should().ContainSingle().Which.Mensaje.Should()
            .Be("Esta asignación ha cambiado. No se ha retirado nada. Revisa la lista actualizada.");
        doble.Retiradas.Should().Equal(AsignacionPendienteId);
        doble.VecesObtenido.Should().Be(3);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public void Si_ya_estaba_retirada_lo_dice_sin_error_y_vuelve_a_leer()
    {
        var doble = new AsignacionesDoble(Detalle()) { RespuestaRetirada = new RespuestaRetiradaTec(ResultadoRetiradaTec.YaRetirada) };

        var cut = RetirarConfirmando(doble, AsignacionConfirmadaId);

        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m => m.Tono == TonoToast.Info
            && m.Mensaje == "Esta asignación ya estaba retirada. No se ha cambiado nada.");
        doble.VecesObtenido.Should().Be(3);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public void Si_la_asignacion_no_se_encuentra_avisa_y_vuelve_a_leer()
    {
        var doble = new AsignacionesDoble(Detalle()) { RespuestaRetirada = new RespuestaRetiradaTec(ResultadoRetiradaTec.NoEncontrada) };

        var cut = RetirarConfirmando(doble, AsignacionPendienteId);

        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m => m.Tono == TonoToast.Error
            && m.Mensaje == "No encontramos esta asignación. No se ha cambiado nada. Actualiza la página.");
        doble.VecesObtenido.Should().Be(3);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public void Si_el_Command_dice_que_no_hay_autoridad_lo_explica_con_el_nombre_de_la_Empresa()
    {
        var doble = new AsignacionesDoble(Detalle()) { RespuestaRetirada = new RespuestaRetiradaTec(ResultadoRetiradaTec.SinAutoridad) };

        RetirarConfirmando(doble, AsignacionConfirmadaId);

        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m => m.Tono == TonoToast.Error
            && m.Mensaje == $"{AvisoSinAutoridadRetirar} No se ha cambiado nada. Pídeselo al Administrador de Montajes Norte S.L.");
        doble.VecesObtenido.Should().Be(3);
    }

    [Fact]
    public void Un_fallo_de_un_behavior_dice_que_no_se_cambio_nada_y_su_motivo()
    {
        const string motivo = "Tu rol solo permite consultar datos.";
        var doble = new AsignacionesDoble(Detalle()) { RespuestaRetirada = new RespuestaRetiradaTec(ResultadoRetiradaTec.Fallo, motivo) };

        var cut = RetirarConfirmando(doble, AsignacionConfirmadaId);

        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m => m.Tono == TonoToast.Error
            && m.Mensaje == $"No hemos podido retirar la asignación. No se ha cambiado nada. {motivo}");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        doble.VecesObtenido.Should().Be(3);
    }

    [Fact]
    public void Un_fallo_sin_motivo_que_ensenar_usa_el_texto_generico()
    {
        var doble = new AsignacionesDoble(Detalle()) { RespuestaRetirada = new RespuestaRetiradaTec(ResultadoRetiradaTec.Fallo) };

        RetirarConfirmando(doble, AsignacionConfirmadaId);

        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m => m.Tono == TonoToast.Error
            && m.Mensaje == "No hemos podido retirar la asignación. No se ha cambiado nada. Inténtalo de nuevo.");
    }

    /// <summary>Una excepción no dice qué pasó: ni éxito ni fracaso, y la tabla se vuelve a leer para que lo diga ella.</summary>
    [Fact]
    public void Una_excepcion_al_retirar_es_un_desenlace_incierto_que_no_afirma_ni_exito_ni_fracaso()
    {
        var doble = new AsignacionesDoble(Detalle()) { FallaAlRetirar = true };

        var cut = RetirarConfirmando(doble, AsignacionConfirmadaId);

        var aviso = Avisos.Should().ContainSingle().Which;
        aviso.Tono.Should().Be(TonoToast.Error, "los de error no se autodescartan");
        aviso.Mensaje.Should().Be("No hemos podido confirmar si se ha retirado la asignación. Comprueba en la tabla si sigue asignada antes de volver a intentarlo.");
        aviso.Mensaje.Should().NotContain("Has retirado").And.NotContain("No se ha cambiado nada");
        doble.VecesObtenido.Should().Be(3);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.FindAll("button").Should().NotContain(b => b.HasAttribute("disabled") && b.TextContent.Contains("Retirar"),
            "la excepción no deja la página bloqueada");
    }

    // ---------- Retirar asignación · cierre de la revisión adversarial (Astra, ronda 1) ----------

    private static readonly Guid OtroContratoId = Guid.Parse("cccccccc-0000-0000-0000-000000000002");

    private static DetalleContratoTec OtroContrato() =>
        Detalle() with
        {
            ContratoAccesoId = OtroContratoId,
            Centro = "Planta Ferrol",
            Asignaciones = [new AsignacionTec(Guid.Parse("eeeeeeee-0000-0000-0000-0000000000a1"), "Pablo Rey Souto", null, "****111K", TipoDocumento: TipoDocumentoTrabajador.Dni, Confirmada: true)],
        };

    private static AsignacionTec Lucia() => new(AsignacionConfirmadaId, "Lucía Pérez Gil", "Soldadora", "****678Z", TipoDocumento: TipoDocumentoTrabajador.Dni, Confirmada: true);

    private static AsignacionTec Ana(bool confirmada = false, bool rechazada = false) =>
        new(AsignacionPendienteId, "Ana Ruiz Sanz", null, "****772D", TipoDocumento: TipoDocumentoTrabajador.Nie, Confirmada: confirmada, Rechazada: rechazada,
            RechazadaEl: rechazada ? new DateOnly(2026, 12, 11) : null);

    /// <summary>
    /// Hallazgo 1 (ALTA): cada carga o cambio de contrato cierra el diálogo e invalida la selección. Sin eso, la respuesta del
    /// contrato B reabría el diálogo con el Centro de B sobre la asignación de A, y el Command recibe solo el id de la asignación.
    /// </summary>
    [Fact]
    public void Cambiar_de_contrato_con_el_dialogo_abierto_lo_cierra_y_no_lo_reabre_sobre_datos_del_otro_contrato()
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionConfirmadaId).Click();
        cut.Find("[role=dialog]").Should().NotBeNull();

        var carga = new TaskCompletionSource<DetalleContratoTec?>();
        doble.Cargas.Enqueue(carga.Task);
        cut.Render(p => p.Add(c => c.ContratoAccesoId, OtroContratoId));

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.FindAll("table").Should().BeEmpty("mientras llega el contrato nuevo no se enseña nada del anterior");
        cut.Find("[aria-busy=true]").Should().NotBeNull();

        carga.SetResult(OtroContrato());
        cut.WaitForAssertion(() => cut.Find("h1").TextContent.Should().Contain("Planta Ferrol"));
        cut.FindAll("[role=dialog]").Should().BeEmpty("la selección era una asignación del otro contrato");
        doble.Retiradas.Should().BeEmpty();
    }

    [Fact]
    public void Recargar_el_contrato_con_el_dialogo_abierto_cierra_el_dialogo()
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionPendienteId).Click();
        cut.Find("[role=dialog]").Should().NotBeNull();

        cut.Render(p => p.Add(c => c.ContratoAccesoId, ContratoId));

        doble.VecesObtenido.Should().Be(2);
        cut.FindAll("[role=dialog]").Should().BeEmpty("lo que se iba a retirar pertenecía al detalle anterior");
        doble.Retiradas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Una_respuesta_de_carga_atrasada_se_descarta_y_no_pisa_la_ultima(bool cancelada)
    {
        var lenta = new TaskCompletionSource<DetalleContratoTec?>();
        var doble = new AsignacionesDoble(Detalle());
        doble.Cargas.Enqueue(lenta.Task);
        var cut = Pintar(doble);
        doble.Cargas.Enqueue(Task.FromResult<DetalleContratoTec?>(Detalle() with { Centro = "Segunda lectura" }));
        cut.Render(p => p.Add(c => c.ContratoAccesoId, ContratoId));
        cut.Find("h1").TextContent.Should().Contain("Segunda lectura");

        // El repintado llega cuando la carga atrasada termina, la descarte o no: es la señal de que ya se ha procesado.
        var renderizados = cut.RenderCount;
        if (cancelada)
            lenta.SetCanceled();
        else
            lenta.SetResult(Detalle() with { Centro = "Primera lectura" });
        cut.WaitForAssertion(() => cut.RenderCount.Should().BeGreaterThan(renderizados));

        cut.Find("h1").TextContent.Should().Contain("Segunda lectura");
        cut.Markup.Should().NotContain("Primera lectura");
        _registro.Entradas.Should().BeEmpty();
        cut.FindAll(".ct-error").Should().BeEmpty();
        Avisos.Should().BeEmpty();
    }

    [Fact]
    public void Un_fallo_de_la_consulta_auxiliar_obsoleta_no_se_registra_ni_deshabilita_retirar()
    {
        var autoridad = new TaskCompletionSource<bool>();
        var doble = new AsignacionesDoble(Detalle(puedeAsignar: false)) { AutoridadRetenida = autoridad.Task };
        var cut = Pintar(doble);
        doble.VecesPuedeRetirar.Should().Be(1);
        doble.Servidor = Detalle();
        cut.Render(p => p.Add(c => c.ContratoAccesoId, ContratoId));

        var renderizados = cut.RenderCount;
        autoridad.SetException(new InvalidOperationException("consulta anterior"));
        cut.WaitForAssertion(() => cut.RenderCount.Should().BeGreaterThan(renderizados));

        _registro.Entradas.Should().BeEmpty();
        BotonRetirar(cut, AsignacionConfirmadaId).HasAttribute("disabled").Should().BeFalse();
    }

    /// <summary>Hallazgo 2 (ALTA): se relee antes de enviar; si la asignación ya no figura, no se envía y se informa.</summary>
    [Fact]
    public void Si_la_asignacion_ya_no_esta_al_confirmar_no_se_envia_nada_y_se_informa()
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionConfirmadaId).Click();
        doble.Servidor = Detalle(asignaciones: [Ana()]);

        Confirmar(cut).Click();

        doble.Retiradas.Should().BeEmpty("la asignación ya no figura en el contrato: no hay nada que enviar");
        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m => m.Tono == TonoToast.Info
            && m.Mensaje == "Esta asignación ya no figura en el contrato, así que no se ha enviado la retirada. No se ha cambiado nada.");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.FindAll("[data-asignacion]").Should().ContainSingle().Which.GetAttribute("data-asignacion").Should().Be(AsignacionPendienteId.ToString());
        doble.VecesObtenido.Should().Be(3);
    }

    [Fact]
    public void Si_el_contrato_ya_no_se_ve_al_confirmar_no_se_envia_nada_y_la_pagina_lo_dice()
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionConfirmadaId).Click();
        doble.Servidor = null;

        Confirmar(cut).Click();

        doble.Retiradas.Should().BeEmpty();
        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m => m.Tono == TonoToast.Info
            && m.Mensaje == "Ya no puedes consultar este contrato. No se ha enviado la retirada y no se ha cambiado nada.");
        cut.Markup.Should().Contain("No encontramos este contrato de acceso entre los tuyos");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    /// <summary>
    /// Hallazgo 2: una Pendiente que el Cliente empresarial confirma con el diálogo abierto perdería la lectura documental sin el
    /// aviso de las Confirmadas. No se envía: el diálogo se actualiza al estado real, avisa y exige confirmar otra vez.
    /// </summary>
    [Fact]
    public async Task Si_la_Pendiente_pasa_a_Confirmada_antes_de_enviar_el_dialogo_se_actualiza_avisa_y_exige_confirmar_otra_vez()
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionPendienteId).Click();
        cut.FindAll("[data-retirar-confirmada]").Should().BeEmpty();
        var anterior = cut.FindComponent<RetirarAsignacionDialogo>().Instance.OnConfirmar;
        var botonAnterior = cut.FindComponents<Boton>().Single(b => b.Instance.Variante == VarianteBoton.Destructivo).Instance;
        doble.Servidor = Detalle(asignaciones: [Lucia(), Ana(confirmada: true)]);

        Confirmar(cut).Click();

        doble.Retiradas.Should().BeEmpty("el estado cambió: hace falta confirmar con el aviso del estado real");
        Avisos.Should().BeEmpty();
        cut.Find("[role=dialog] .modal-sobretitulo").TextContent.Should().Be("Asignación confirmada");
        cut.Find("[data-retirar-cambio]").TextContent.Should().Contain(
            "Esta asignación ha cambiado mientras la revisabas. No se ha retirado nada. Comprueba el aviso y confirma otra vez si quieres retirarla.");
        cut.Find("[data-retirar-confirmada] span").TextContent.Should().Be(AvisoConfirmada);
        cut.FindAll("[data-retirar-pendiente]").Should().BeEmpty();
        Confirmar(cut).HasAttribute("disabled").Should().BeFalse("se puede confirmar otra vez");
        cut.FindComponents<Boton>().Single(b => b.Instance.Variante == VarianteBoton.Destructivo).Instance.Should()
            .NotBeSameAs(botonAnterior, "un clic en cola no debe consultar el evento de la versión nueva");

        await cut.InvokeAsync(() => anterior.InvokeAsync());

        doble.VecesObtenido.Should().Be(2, "el clic del aviso anterior ni siquiera debe releer");
        doble.Retiradas.Should().BeEmpty();
        cut.Find("[data-retirar-cambio]").Should().NotBeNull();
        Confirmar(cut).Click();

        doble.Retiradas.Should().Equal(AsignacionPendienteId);
        Avisos.Should().ContainSingle().Which.Mensaje.Should().Be(
            "Has retirado a Ana Ruiz Sanz de este contrato. Conservas Rías Altas S.A. ya no lee sus documentos por él.");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public void Si_el_Cliente_rechaza_la_asignacion_antes_de_enviar_no_se_retira_y_se_dice_como_volver_a_incluirla()
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionPendienteId).Click();
        doble.Servidor = Detalle(asignaciones: [Lucia(), Ana(rechazada: true)]);

        Confirmar(cut).Click();

        doble.Retiradas.Should().BeEmpty("el Command admitiría retirar una Rechazada, la pantalla no");
        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m => m.Tono == TonoToast.Info
            && m.Mensaje == "Conservas Rías Altas S.A. ha rechazado esta asignación mientras la revisabas, así que no se ha enviado la retirada. "
                          + "No se ha cambiado nada. Para volver a incluirla, asígnala de nuevo.");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.Find($"tr[data-asignacion='{AsignacionPendienteId}']").QuerySelectorAll("button").Should().BeEmpty();
    }

    [Fact]
    public void Si_falla_la_relectura_previa_no_se_envia_nada_se_dice_y_el_dialogo_sigue_abierto_para_reintentar()
    {
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionConfirmadaId).Click();
        doble.FallaAlCargar = true;

        Confirmar(cut).Click();

        doble.Retiradas.Should().BeEmpty();
        Avisos.Should().ContainSingle().Which.Should().Match<ToastMensaje>(m => m.Tono == TonoToast.Error
            && m.Mensaje == "No hemos podido comprobar el estado actual de la asignación. No se ha enviado la retirada y no se ha cambiado nada. Inténtalo de nuevo.");
        cut.Find("[role=dialog]").Should().NotBeNull();
        Confirmar(cut).TextContent.Trim().Should().Be("Retirar asignación");
        Confirmar(cut).HasAttribute("disabled").Should().BeFalse();

        doble.FallaAlCargar = false;
        Confirmar(cut).Click();

        doble.Retiradas.Should().Equal(AsignacionConfirmadaId);
    }

    [Fact]
    public async Task Cancelar_la_relectura_previa_no_envia_nada_y_desbloquea_el_dialogo()
    {
        var modulo = JSInterop.SetupModule("./js/dialogo-foco.js");
        modulo.Mode = JSRuntimeMode.Loose;
        modulo.SetupVoid("enfocarSelector", _ => true).SetException(new JSException("fallo al enfocar"));
        var previa = new TaskCompletionSource<DetalleContratoTec?>();
        var doble = new AsignacionesDoble(Detalle());
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionPendienteId).Click();
        doble.Cargas.Enqueue(previa.Task);
        var anterior = cut.FindComponent<RetirarAsignacionDialogo>().Instance.OnConfirmar;
        var confirmacion = cut.InvokeAsync(() => anterior.InvokeAsync());
        Confirmar(cut).HasAttribute("disabled").Should().BeTrue();

        previa.SetCanceled();
        await confirmacion;

        Avisos.Should().ContainSingle().Which.Mensaje.Should().Contain("No se ha enviado la retirada y no se ha cambiado nada.");
        var cuerpo = cut.Find("[role=dialog] .ra-cuerpo");
        cuerpo.Id.Should().NotBeNullOrEmpty();
        modulo.Invocations["enfocarSelector"].Should().ContainSingle().Which.Arguments[0].Should().Be($"[role=dialog]:has(#{cuerpo.Id})");
        Confirmar(cut).HasAttribute("disabled").Should().BeFalse();
        await cut.InvokeAsync(() => anterior.InvokeAsync());
        doble.VecesObtenido.Should().Be(2);
        doble.Retiradas.Should().BeEmpty();
        Confirmar(cut).Click();
        doble.Retiradas.Should().Equal(AsignacionPendienteId);
    }

    /// <summary>Hallazgo 3 (MEDIA): una cancelación también es un desenlace incierto mientras la página siga activa.</summary>
    [Theory]
    [InlineData(typeof(OperationCanceledException))]
    [InlineData(typeof(TaskCanceledException))]
    public void Una_cancelacion_al_retirar_es_un_desenlace_incierto_si_la_pagina_sigue_activa(Type tipo)
    {
        var doble = new AsignacionesDoble(Detalle()) { ExcepcionAlRetirar = (Exception)Activator.CreateInstance(tipo)! };

        var cut = RetirarConfirmando(doble, AsignacionConfirmadaId);

        var aviso = Avisos.Should().ContainSingle().Which;
        aviso.Tono.Should().Be(TonoToast.Error);
        aviso.Mensaje.Should().Be("No hemos podido confirmar si se ha retirado la asignación. Comprueba en la tabla si sigue asignada antes de volver a intentarlo.");
        aviso.Mensaje.Should().NotContain("Has retirado").And.NotContain("No se ha cambiado nada");
        doble.VecesObtenido.Should().Be(3, "la tabla se vuelve a leer para que diga qué pasó");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public async Task Una_cancelacion_con_la_pagina_descartada_avisa_del_desenlace_incierto_sin_modificarla()
    {
        var retenida = new TaskCompletionSource<RespuestaRetiradaTec>();
        var doble = new AsignacionesDoble(Detalle()) { RetiradaRetenida = retenida.Task };
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionConfirmadaId).Click();
        var dialogo = cut.FindComponent<RetirarAsignacionDialogo>();
        var confirmacion = cut.InvokeAsync(() => dialogo.Instance.OnConfirmar.InvokeAsync());
        doble.Retiradas.Should().ContainSingle("la retirada ya salió y queda pendiente de respuesta");

        cut.Instance.Dispose();
        var paginaDescartada = cut.Markup;
        retenida.SetCanceled();
        await confirmacion;

        var aviso = Avisos.Should().ContainSingle().Which;
        aviso.Tono.Should().Be(TonoToast.Error);
        aviso.Mensaje.Should().Be("Lucía Pérez Gil · Fábrica Vigo Bouzas — No hemos podido confirmar si se ha retirado la asignación. Comprueba en la tabla si sigue asignada antes de volver a intentarlo.");
        cut.MarkupMatches(paginaDescartada); // ignora los identificadores internos de los manejadores de eventos
        doble.VecesObtenido.Should().Be(2, "carga inicial y relectura previa; una página descartada no vuelve a leer");
    }

    [Fact]
    public async Task Al_volver_al_contrato_original_retirar_sigue_deshabilitado_hasta_que_termina_su_retirada()
    {
        var retenida = new TaskCompletionSource<RespuestaRetiradaTec>();
        var doble = new AsignacionesDoble(Detalle()) { RetiradaRetenida = retenida.Task };
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionConfirmadaId).Click();
        var confirmar = cut.FindComponent<RetirarAsignacionDialogo>().Instance.OnConfirmar;
        var retirada = cut.InvokeAsync(() => confirmar.InvokeAsync());
        doble.Retiradas.Should().Equal(AsignacionConfirmadaId);
        BotonRetirar(cut, AsignacionConfirmadaId).HasAttribute("disabled").Should().BeTrue();

        var otro = OtroContrato();
        doble.Servidor = otro;
        cut.Render(p => p.Add(c => c.ContratoAccesoId, OtroContratoId));
        BotonRetirar(cut, otro.Asignaciones.Single().AsignacionId).HasAttribute("disabled").Should().BeFalse();

        doble.Servidor = Detalle();
        cut.Render(p => p.Add(c => c.ContratoAccesoId, ContratoId));
        BotonRetirar(cut, AsignacionConfirmadaId).HasAttribute("disabled").Should().BeTrue("la retirada original sigue en curso");

        retenida.SetResult(new RespuestaRetiradaTec(ResultadoRetiradaTec.Hecho));
        await retirada;

        BotonRetirar(cut, AsignacionConfirmadaId).HasAttribute("disabled").Should().BeFalse();
        doble.VecesObtenido.Should().Be(4, "el resultado tardío no recarga el contrato al que se ha vuelto");
    }

    [Theory]
    [InlineData(true, ResultadoRetiradaTec.Hecho)]
    [InlineData(true, ResultadoRetiradaTec.NoEncontrada)]
    [InlineData(true, null)]
    [InlineData(false, ResultadoRetiradaTec.Hecho)]
    [InlineData(false, ResultadoRetiradaTec.NoEncontrada)]
    [InlineData(false, null)]
    public async Task El_resultado_tardio_nombra_al_Trabajador_original_sin_recargar_ni_tocar_el_otro_dialogo(
        bool descartar, ResultadoRetiradaTec? resultado)
    {
        var retenida = new TaskCompletionSource<RespuestaRetiradaTec>();
        var doble = new AsignacionesDoble(Detalle()) { RetiradaRetenida = retenida.Task };
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionConfirmadaId).Click();
        var confirmar = cut.FindComponent<RetirarAsignacionDialogo>().Instance.OnConfirmar;
        var retirada = cut.InvokeAsync(() => confirmar.InvokeAsync());
        doble.Retiradas.Should().Equal(AsignacionConfirmadaId);

        if (descartar)
        {
            cut.Instance.Dispose();
        }
        else
        {
            var otro = OtroContrato();
            doble.Servidor = otro;
            cut.Render(p => p.Add(c => c.ContratoAccesoId, OtroContratoId));
            BotonRetirar(cut, otro.Asignaciones.Single().AsignacionId).Click();
            cut.Find("[role=dialog] h2").TextContent.Should().Contain("Pablo Rey Souto");
        }

        if (resultado is { } definitivo)
            retenida.SetResult(new RespuestaRetiradaTec(definitivo));
        else
            retenida.SetException(new InvalidOperationException("detalle interno"));
        await retirada;

        doble.VecesObtenido.Should().Be(descartar ? 2 : 3, "la respuesta anterior no inicia ninguna carga");
        var aviso = Avisos.Should().ContainSingle().Which;
        aviso.Tono.Should().Be(resultado == ResultadoRetiradaTec.Hecho ? TonoToast.Exito : TonoToast.Error);
        var mensaje = resultado switch
        {
            ResultadoRetiradaTec.Hecho => "Has retirado a Lucía Pérez Gil de este contrato. Conservas Rías Altas S.A. ya no lee sus documentos por él.",
            ResultadoRetiradaTec.NoEncontrada => "No encontramos esta asignación. No se ha cambiado nada. Actualiza la página.",
            _ => "No hemos podido confirmar si se ha retirado la asignación. Comprueba en la tabla si sigue asignada antes de volver a intentarlo.",
        };
        var origen = resultado == ResultadoRetiradaTec.Hecho ? "Fábrica Vigo Bouzas" : "Lucía Pérez Gil · Fábrica Vigo Bouzas";
        aviso.Mensaje.Should().Be($"{origen} — {mensaje}");
        if (!descartar)
        {
            cut.Find("h1").TextContent.Should().Contain("Planta Ferrol");
            cut.Find("[role=dialog] h2").TextContent.Should().Contain("Pablo Rey Souto");
            Confirmar(cut).HasAttribute("disabled").Should().BeFalse();
        }
    }

    /// <summary>Hallazgo 4 (MEDIA): «No encontrada» y «Sin autoridad» también dicen que no se ha cambiado nada (ver sus pruebas de resultado).</summary>
    [Theory]
    [InlineData(ResultadoRetiradaTec.NoEncontrada)]
    [InlineData(ResultadoRetiradaTec.SinAutoridad)]
    [InlineData(ResultadoRetiradaTec.YaRetirada)]
    [InlineData(ResultadoRetiradaTec.Fallo)]
    public void Los_resultados_definitivos_dicen_todos_que_no_se_ha_cambiado_nada(ResultadoRetiradaTec resultado)
    {
        var doble = new AsignacionesDoble(Detalle()) { RespuestaRetirada = new RespuestaRetiradaTec(resultado) };

        RetirarConfirmando(doble, AsignacionConfirmadaId);

        Avisos.Should().ContainSingle().Which.Mensaje.Should().Contain("No se ha cambiado nada");
    }

    [Theory]
    [InlineData(EstadoContratoTec.Finalizado, false)]
    [InlineData(EstadoContratoTec.Cancelado, false)]
    [InlineData(EstadoContratoTec.Suspendido, true)]
    [InlineData(EstadoContratoTec.Activo, false)]
    [InlineData(EstadoContratoTec.Activo, true)]
    public void Los_avisos_solo_dependen_del_estado_de_la_asignacion(EstadoContratoTec estado, bool puedeAsignar)
    {
        var detalle = Detalle(estado, puedeAsignar: puedeAsignar);
        if (estado == EstadoContratoTec.Activo && puedeAsignar)
            detalle = detalle with { FechaInicio = new DateOnly(2099, 1, 1), FechaFin = null };
        var cut = Pintar(new AsignacionesDoble(detalle));

        BotonRetirar(cut, AsignacionConfirmadaId).Click();
        cut.Find("[data-retirar-confirmada] span").TextContent.Should().Be(AvisoConfirmada);
        cut.FindAll("[data-retirar-cambio]").Should().BeEmpty();
        cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Cancelar").Click();

        BotonRetirar(cut, AsignacionPendienteId).Click();
        cut.Find("[data-retirar-pendiente] span").TextContent.Should().Be(AvisoPendiente);
        cut.FindAll("[data-retirar-cambio]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoContratoTec.Suspendido, EstadoContratoTec.Activo)]
    [InlineData(EstadoContratoTec.Finalizado, EstadoContratoTec.Finalizado)]
    public void La_Confirmada_conserva_su_aviso_y_su_resultado_aunque_el_contrato_se_reanude_o_haya_terminado(
        EstadoContratoTec inicial, EstadoContratoTec alConfirmar)
    {
        var doble = new AsignacionesDoble(Detalle(inicial, puedeAsignar: false));
        var cut = Pintar(doble);
        BotonRetirar(cut, AsignacionConfirmadaId).Click();
        cut.Find("[data-retirar-confirmada] span").TextContent.Should().Be(AvisoConfirmada);
        doble.Servidor = Detalle(alConfirmar, puedeAsignar: alConfirmar == EstadoContratoTec.Activo);

        Confirmar(cut).Click();

        doble.Retiradas.Should().Equal(AsignacionConfirmadaId);
        Avisos.Should().ContainSingle().Which.Mensaje.Should().Be(
            "Has retirado a Lucía Pérez Gil de este contrato. Conservas Rías Altas S.A. ya no lee sus documentos por él.");
    }

    /// <summary>Hallazgo 8 (BAJA): el selector aislado no alcanzaba el &lt;button&gt; de Boton, y el color lo imponía una clase con !important.</summary>
    [Fact]
    public void El_estilo_de_retirar_llega_al_boton_con_deep_sin_important_y_sin_la_clase_que_impone_el_acento()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle()));

        var boton = BotonRetirar(cut, AsignacionConfirmadaId);
        boton.ClassList.Should().Contain("ct-retirar").And.NotContain("accion-fila-enlace");

        var css = Regex.Replace(LeerWeb("Features", "Inbound", "TenantTec", "Pages", "DetalleContratoAccesoTec.razor.css"), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        css.Should().MatchRegex(@"\.ct-acciones\s+::deep\s+\.ct-retirar\s*\{");
        Regex.Matches(css, @"(?<!::deep\s)\.ct-retirar").Should().BeEmpty("un .ct-retirar aislado no alcanza el <button> que pinta Boton");
        css.Should().NotContain("!important");
    }

    /// <summary>Los dos recursos tienen las mismas claves de retirar y, en cada una, los mismos marcadores de formato.</summary>
    [Fact]
    public void Los_dos_recursos_tienen_las_mismas_claves_de_retirar_con_los_mismos_marcadores()
    {
        static Dictionary<string, string> Claves(string fichero) =>
            XDocument.Load(RutaWeb("Features", "Inbound", "TenantTec", "Recursos", fichero)).Root!.Elements("data")
                .Where(d => ((string)d.Attribute("name")!).StartsWith("Ra", StringComparison.Ordinal))
                .ToDictionary(d => (string)d.Attribute("name")!, d => (string)d.Element("value")!);
        static string[] Marcadores(string valor) => Regex.Matches(valor, @"\{\d+\}").Select(m => m.Value).Distinct().Order().ToArray();

        var es = Claves("TextosInboundTenantTec.resx");
        var ca = Claves("TextosInboundTenantTec.ca-ES.resx");

        es.Should().NotBeEmpty();
        ca["RaAvisoPendiente"].Should().Be("Si {0} tenia aquesta assignació per decidir, deixarà de veure-la.");
        ca.Keys.Should().BeEquivalentTo(es.Keys);
        foreach (var (clave, valor) in es)
        {
            Marcadores(ca[clave]).Should().Equal(Marcadores(valor), clave);
        }
    }

    private static string RutaWeb(params string[] partes)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CaeManager.slnx")))
            dir = Path.GetDirectoryName(dir);
        dir.Should().NotBeNull("se necesita la raíz del repositorio para leer el fichero");
        return Path.Combine([dir!, "src", "CaeManager.Web", .. partes]);
    }

    private static string LeerWeb(params string[] partes) => File.ReadAllText(RutaWeb(partes));
    [Fact]
    public void Sin_jerga_interna_en_el_dialogo_de_retirar()
    {
        var cut = Pintar(new AsignacionesDoble(Detalle()));
        BotonRetirar(cut, AsignacionConfirmadaId).Click();
        var texto = cut.Find("[role=dialog]").TextContent;

        foreach (var jerga in new[] { "Tenant", "TEC", "TCE", "Inbound" })
            texto.Should().NotContain(jerga);
    }
    // ---------- Drawer (2.2 y 2.4) ----------

    [Theory]
    [InlineData(EstadoLecturaTenantTce.SinConsentimiento, "Ahora mismo no se entregan ni se validan.")]
    [InlineData(EstadoLecturaTenantTce.RevocadaPorTi, "Ahora mismo no se entregan ni se validan.")]
    [InlineData(null, "El estado de la entrega y la validación no está disponible.")]
    [InlineData(EstadoLecturaTenantTce.Lee, null)]
    public async Task El_drawer_informa_de_la_entrega_sin_impedir_asignar(EstadoLecturaTenantTce? lectura, string? aviso)
    {
        var dto = new AsignacionesContratoTecDto(ContratoId, CentroId, null, "Conservas Rías Altas S.A.", null, "Activo",
            new DateOnly(2026, 12, 14), null, [],
            [new TrabajadorAsignableTecDto(MarcosId, "Marcos", "Vidal Roca", null, YaAsignado: false)], PuedeAsignar: true);
        var mediador = new MediadorFijo(detalle: dto, quienLee: lectura is { } estado
            ? LecturaParaEntregaTec.Panorama(ContratoId, estado) : null, fallaLectura: lectura is null);
        Services.AddSingleton<IMediator>(mediador);
        Services.AddScoped<IAsignacionesContratoTenantTec, AsignacionesContratoTenantTecConBackend>();
        var detalle = await Services.GetRequiredService<IAsignacionesContratoTenantTec>().ObtenerAsync(ContratoId);
        var cut = Render<AsignarTrabajadoresDrawer>(p => p.Add(c => c.Visible, true).Add(c => c.Detalle, detalle!));

        var texto = cut.Find(".atd-aviso-info").TextContent;
        texto.Should().NotContain("se aportan solos").And.NotContain("Pendiente de validación");
        if (lectura is EstadoLecturaTenantTce.SinConsentimiento or EstadoLecturaTenantTce.RevocadaPorTi)
            texto.Should().NotContain("confirma o rechaza la asignación.");
        else
            texto.Should().Contain("Quedarán «Pendiente de confirmar»: Conservas Rías Altas S.A. confirma o rechaza la asignación.");
        if (aviso is null)
            texto.Should().NotContain("se guardan en tu organización");
        else
            texto.Should().Contain("se guardan en tu organización").And.Contain(aviso)
                .And.NotContain("Fallo de lectura");
        if (lectura is null)
            texto.Should().MatchRegex(@"la asignación\.\s+Los documentos", "las dos frases van separadas");
        Marcar(cut, MarcosId);
        Primario(cut).HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public void Asignacion_sin_confirmacion_descarta_la_seleccion_relee_y_cierra_el_drawer()
    {
        var doble = new AsignacionesDoble(null)
        {
            AsignacionRetenida = Task.FromException<ResultadoAsignacionTec>(
                new CaeManager.Application.Common.ConfirmacionDeComandoInciertaException(new TimeoutException())),
        };
        var relecturas = 0;
        var visibilidad = new List<bool>();
        var cut = PintarDrawer(doble, Detalle(), () => relecturas++, visibilidad.Add);
        Marcar(cut, MarcosId);

        Primario(cut).Click();

        cut.WaitForAssertion(() => relecturas.Should().Be(1));
        visibilidad.Should().Equal(false);
        cut.Find("[data-seleccionados]").TextContent.Should().Contain("0");
        doble.Asignados.Should().ContainSingle();
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Mensaje.Should().Contain("Revisa las asignaciones del contrato");
    }

    [Fact]
    public void Drawer_lista_los_Trabajadores_de_la_Empresa_con_el_aviso_de_pendientes()
    {
        var cut = PintarDrawer(new AsignacionesDoble(null), Detalle(trabajadores:
        [
            new TrabajadorAsignableTec(LuciaId, "Lucía Pérez Gil", "Soldadora", YaAsignado: true, Empresa: "Montajes Norte S.L."),
            new TrabajadorAsignableTec(MarcosId, "Marcos Vidal Roca", "Electricista", YaAsignado: false, Empresa: "Montajes Norte S.L."),
            new TrabajadorAsignableTec(AnaId, "Ana Ruiz Sanz", null, YaAsignado: false, Empresa: "Montajes Norte S.L."),
        ]));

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

    [Fact]
    public void Drawer_dos_Trabajadores_con_el_mismo_nombre_se_distinguen_por_su_documento()
    {
        var doble = new AsignacionesDoble(null);
        var cut = PintarDrawer(doble, Detalle(trabajadores:
        [
            new TrabajadorAsignableTec(MarcosId, "Marcos Vidal Roca", "Electricista", YaAsignado: false, "****678Z"),
            new TrabajadorAsignableTec(AnaId, "Marcos Vidal Roca", "Electricista", YaAsignado: false, "****001R"),
        ]));

        cut.FindAll("[data-documento]").Select(d => d.TextContent).Should().Equal("****678Z", "****001R");
        cut.FindAll("[data-empresa]").Should().BeEmpty("sin Empresa empleadora no se pinta la línea");
        cut.FindAll("label[data-trabajador] input")
            .Single(i => i.GetAttribute("aria-label")!.Contains("Marcos Vidal Roca · ****001R", StringComparison.Ordinal)).Change(true);
        Primario(cut).Click();

        doble.Asignados.Should().ContainSingle().Which.Should().Equal(AnaId);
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

    [Theory]
    [InlineData("678Z")]
    [InlineData("678z")]
    public async Task Drawer_el_buscador_encuentra_por_el_documento_que_se_ve_y_no_lo_lleva_a_la_direccion(string termino)
    {
        var cut = PintarDrawer(new AsignacionesDoble(null), Detalle(trabajadores:
        [
            new TrabajadorAsignableTec(MarcosId, "Marcos Vidal Roca", "Electricista", YaAsignado: false, "****678Z"),
            new TrabajadorAsignableTec(AnaId, "Marcos Vidal Roca", "Electricista", YaAsignado: false, "****001R"),
        ]));
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var direccion = navegacion.Uri;

        await cut.Find("input[type=search]").InputAsync(termino);

        cut.WaitForAssertion(() => cut.FindAll("label[data-trabajador]").Should().ContainSingle()
            .Which.GetAttribute("data-trabajador").Should().Be(MarcosId.ToString()));
        navegacion.Uri.Should().Be(direccion);
    }

    [Theory]
    [InlineData("es-ES", "Pasaporte ****301A")]
    [InlineData("ca-ES", "Passaport ****301A")]
    public async Task Drawer_el_buscador_admite_el_documento_copiado_con_su_tipo(string cultura, string termino)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            var cut = PintarDrawer(new AsignacionesDoble(null), Detalle(trabajadores:
            [
                // La misma máscara con otro tipo y el mismo tipo con otra máscara: hacen falta las dos partes.
                new TrabajadorAsignableTec(MarcosId, "Marcos Vidal Roca", null, YaAsignado: false, "****301A", TipoDocumentoTrabajador.Pasaporte),
                new TrabajadorAsignableTec(AnaId, "Ana Ruiz Sanz", null, YaAsignado: false, "****301A", TipoDocumentoTrabajador.Dni),
                new TrabajadorAsignableTec(LuciaId, "Lucía Pérez Gil", null, YaAsignado: false, "****3456", TipoDocumentoTrabajador.Pasaporte),
            ]));

            await cut.Find("input[type=search]").InputAsync(termino);

            cut.WaitForAssertion(() => cut.FindAll("label[data-trabajador]").Should().ContainSingle()
                .Which.GetAttribute("data-trabajador").Should().Be(MarcosId.ToString()));
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void Drawer_las_casillas_nombran_el_tipo_de_documento_y_la_Empresa_empleadora()
    {
        var cut = PintarDrawer(new AsignacionesDoble(null), Detalle(trabajadores:
        [
            new TrabajadorAsignableTec(MarcosId, "Ana Alba", null, YaAsignado: false, "****301A", TipoDocumentoTrabajador.Dni, "Montajes Norte S.L."),
            new TrabajadorAsignableTec(AnaId, "Ana Alba", null, YaAsignado: false, "****301A", TipoDocumentoTrabajador.Pasaporte, "Montajes Sur S.L."),
        ]));

        cut.FindAll("label[data-trabajador] input").Select(i => i.GetAttribute("aria-label")).Should().Equal(
            "Seleccionar a Ana Alba · DNI ****301A · Montajes Norte S.L.",
            "Seleccionar a Ana Alba · Pasaporte ****301A · Montajes Sur S.L.");
        cut.FindAll("[data-empresa]").Select(e => e.TextContent).Should().Equal("Montajes Norte S.L.", "Montajes Sur S.L.");
    }

    [Theory]
    [InlineData("Montajes Norte S.L.", "Trabajadores de Montajes Norte S.L.")]
    [InlineData("Montajes Sur S.L.", "Trabajadores")]
    [InlineData("", "Trabajadores")]
    public void Drawer_solo_atribuye_la_lista_a_la_Empresa_propia_si_todas_las_filas_constan_como_suyas(string segunda, string cabecera)
    {
        var cut = PintarDrawer(new AsignacionesDoble(null), Detalle(trabajadores:
        [
            new TrabajadorAsignableTec(MarcosId, "Marcos Vidal Roca", null, YaAsignado: false, Empresa: "Montajes Norte S.L."),
            new TrabajadorAsignableTec(AnaId, "Ana Ruiz Sanz", null, YaAsignado: false, Empresa: segunda),
        ]));

        cut.Find(".atd-seleccion-cab strong").TextContent.Should().Be(cabecera);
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

        cut.Markup.Should().Contain("Incidencia al asignar a los Trabajadores. Revisa las asignaciones del contrato antes de volver a intentarlo.")
            .And.NotContain("No se ha guardado", "el fallo puede llegar después de guardar");
        cut.Find("[data-seleccionados]").TextContent.Should().Be("2 seleccionados");
        cut.Find($"label[data-trabajador='{MarcosId}'] input").HasAttribute("checked").Should().BeTrue();
        asignado.Should().BeFalse();
    }

    [Theory]
    [InlineData(ResultadoAsignacionTec.LimiteDeLaEmpresa, "límite de Trabajadores de tu empresa")]
    [InlineData(ResultadoAsignacionTec.LimiteDeLaSubcontratista, "límite de Trabajadores de una subcontratista")]
    public void Drawer_si_no_caben_dice_que_limite_y_conserva_la_seleccion(ResultadoAsignacionTec resultado, string texto)
    {
        var cut = PintarDrawer(new AsignacionesDoble(null) { Resultado = resultado }, Detalle());

        Marcar(cut, MarcosId);
        Primario(cut).Click();

        cut.Markup.Should().Contain("No se ha asignado a nadie").And.Contain(texto).And.NotContain("Incidencia al asignar");
        cut.Find("[data-seleccionados]").TextContent.Should().Be("1 seleccionado");
    }

    [Fact]
    public void Drawer_si_el_servicio_lanza_es_el_mismo_error()
    {
        var cut = PintarDrawer(new AsignacionesDoble(null) { FallaAlAsignar = true }, Detalle());

        Marcar(cut, MarcosId);
        Primario(cut).Click();

        cut.Markup.Should().Contain("Incidencia al asignar a los Trabajadores");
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
            [new AsignacionContratoTecDto(AsignacionPendienteId, AnaId, "Ana", "Ruiz Sanz", null, "****772D", TipoDocumento: TipoDocumentoTrabajador.Nie, Confirmada: false,
                Empresa: "Montajes Norte S.L.")],
            [new TrabajadorAsignableTecDto(MarcosId, "Marcos", "Vidal Roca", "Electricista", YaAsignado: false, "****678Z",
                TipoDocumentoTrabajador.Pasaporte, "Montajes Sur S.L.")], PuedeAsignar: puedeAsignar);
        var mediador = new MediadorFijo(detalle: dto);

        var detalle = await Adaptador(mediador).ObtenerAsync(ContratoId);

        mediador.Recibidos[0].Should().Be(new ObtenerAsignacionesContratoTecQuery(ContratoId));
        mediador.Recibidos.Should().HaveCount(puedeAsignar ? 2 : 1);
        if (puedeAsignar)
            mediador.Recibidos[1].Should().BeOfType<ObtenerQuienLeeQuery>();
        detalle!.Entrega.Should().Be(EstadoEntregaTec.NoDisponible);
        detalle.ContratoAccesoId.Should().Be(ContratoId);
        detalle.CentroId.Should().Be(CentroId);
        detalle.Centro.Should().Be("Centro sin nombre disponible");
        detalle.Estado.Should().Be(EstadoContratoTec.Activo);
        detalle.Asignaciones.Should().ContainSingle().Which.Should().Be(
            new AsignacionTec(AsignacionPendienteId, "Ana Ruiz Sanz", null, "****772D", TipoDocumentoTrabajador.Nie, false, Empresa: "Montajes Norte S.L."));
        detalle.Trabajadores.Should().ContainSingle().Which.Should().Be(
            new TrabajadorAsignableTec(MarcosId, "Marcos Vidal Roca", "Electricista", false, "****678Z",
                TipoDocumentoTrabajador.Pasaporte, "Montajes Sur S.L."));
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

    [Theory]
    [InlineData(false, ResultadoAsignacionTec.LimiteDeLaEmpresa)]
    [InlineData(true, ResultadoAsignacionTec.LimiteDeLaSubcontratista)]
    public async Task El_adaptador_distingue_el_limite_que_se_supera(bool deSubcontratista, ResultadoAsignacionTec esperado) =>
        (await Adaptador(new MediadorFijo(alAsignar: Result.Fallo<IReadOnlyList<Guid>>(DecisionesTenantTecErrores.LimiteAlcanzado(deSubcontratista))))
            .AsignarAsync(ContratoId, CentroId, [MarcosId])).Should().Be(esperado);

    [Fact]
    public async Task El_adaptador_manda_el_Command_de_retirar_con_la_asignacion_y_dice_Hecho()
    {
        var mediador = new MediadorFijo(alRetirar: Result.Exito());

        var fila = Detalle().Asignaciones.Single(a => a.Confirmada);
        (await Adaptador(mediador).RetirarAsync(fila)).Should().Be(new RespuestaRetiradaTec(ResultadoRetiradaTec.Hecho));

        mediador.Recibidos.Should().ContainSingle().Which.Should().Be(
            new RetirarTrabajadorContratoAccesoCommand(AsignacionConfirmadaId, EstadoAsignacionTrabajadorContrato.Confirmada));
    }

    [Fact]
    public async Task El_adaptador_distingue_no_encontrada_ya_retirada_y_falta_de_autoridad()
    {
        async Task<RespuestaRetiradaTec> Con(Error error) =>
            await Adaptador(new MediadorFijo(alRetirar: Result.Fallo(error)))
                .RetirarAsync(Detalle().Asignaciones.Single(a => a.Confirmada));

        (await Con(DecisionesTenantTecErrores.AsignacionNoEncontrada)).Should().Be(new RespuestaRetiradaTec(ResultadoRetiradaTec.NoEncontrada));
        (await Con(RetirarTrabajadorContratoAccesoCommand.EstadoCambiado))
            .Should().Be(new RespuestaRetiradaTec(ResultadoRetiradaTec.EstadoCambiado));
        (await Con(DecisionesTenantTecErrores.YaRetirada)).Should().Be(new RespuestaRetiradaTec(ResultadoRetiradaTec.YaRetirada));
        foreach (var sinAutoridad in new[]
                 {
                     AutorizacionLecturaAutoridad.SoloAdministrador,
                     DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia,
                     DecisionesTenantTecErrores.SinActuarEnNombreDeOtro,
                 })
        {
            (await Con(sinAutoridad)).Should().Be(new RespuestaRetiradaTec(ResultadoRetiradaTec.SinAutoridad), sinAutoridad.Codigo);
        }
    }

    /// <summary>Hallazgo 5 (MEDIA): los códigos conocidos de los behaviors se traducen con recursos; el texto del servidor nunca llega a la pantalla.</summary>
    [Fact]
    public async Task El_adaptador_traduce_con_recursos_los_codigos_conocidos_de_los_behaviors()
    {
        async Task<RespuestaRetiradaTec> Con(Error error) =>
            await Adaptador(new MediadorFijo(alRetirar: Result.Fallo(error)))
                .RetirarAsync(Detalle().Asignaciones.Single(a => a.Confirmada));

        foreach (var (codigo, esperado) in new[]
                 {
                     ("Autorizacion.SoloLectura", "Tu rol solo permite consultar datos."),
                     ("Autorizacion.SesionPrivilegiadaSoloLectura", "Esta sesión es de solo consulta."),
                     ("AutorizacionInbound.SinCapacidad", "No tienes permiso para retirar asignaciones en esta organización."),
                     ("Contexto.SeleccionObsoleta", "La selección de organización ya no está vigente. Actualiza la página e inténtalo de nuevo."),
                     ("Tenant.Suspendido", "Esta organización está suspendida. Contacta con nosotros."),
                     ("Comercial.Suspendido", "Esta cuenta está suspendida por impago. Contacta con nosotros para reactivarla."),
                     ("Comercial.SoloLectura", "Esta cuenta está en modo de solo lectura por un impago pendiente. Contacta con nosotros para regularizarlo."),
                 })
        {
            (await Con(Error.Crear(codigo, "Texto del servidor, que no se enseña."))).Should()
                .Be(new RespuestaRetiradaTec(ResultadoRetiradaTec.Fallo, esperado), codigo);
        }
    }

    [Theory]
    [InlineData("Contexto.SeleccionObsoleta", "La selecció d'organització ja no és vigent. Actualitza la pàgina i torna-ho a provar.")]
    [InlineData("Tenant.Suspendido", "Aquesta organització està suspesa. Contacta amb nosaltres.")]
    [InlineData("Comercial.Suspendido", "Aquest compte està suspès per impagament. Contacta amb nosaltres per reactivar-lo.")]
    [InlineData("Comercial.SoloLectura", "Aquest compte està en mode de només lectura per un impagament pendent. Contacta amb nosaltres per regularitzar-lo.")]
    public async Task El_adaptador_traduce_el_motivo_al_idioma_de_la_persona(string codigo, string esperado)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ca-ES");

            var respuesta = await Adaptador(new MediadorFijo(alRetirar: Result.Fallo(Error.Crear(codigo, "Texto en castellano."))))
                .RetirarAsync(Detalle().Asignaciones.Single(a => a.Confirmada));

            respuesta.Should().Be(new RespuestaRetiradaTec(ResultadoRetiradaTec.Fallo, esperado));
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    /// <summary>
    /// Ni por el prefijo del código ni por ser un <c>Autorizacion.*</c>: un código sin recurso propio cae al texto genérico, aunque su
    /// mensaje nombre mecanismos internos (el real de <c>AutorizacionEscrituraBehavior</c> dice «break-glass» y «camino de escritura»).
    /// </summary>
    [Fact]
    public async Task El_adaptador_no_ensena_el_mensaje_de_otros_rechazos_ni_el_de_un_codigo_de_autorizacion_sin_recurso()
    {
        async Task<RespuestaRetiradaTec> Con(Error error) =>
            await Adaptador(new MediadorFijo(alRetirar: Result.Fallo(error)))
                .RetirarAsync(Detalle().Asignaciones.Single(a => a.Confirmada));

        foreach (var error in new[]
                 {
                     DecisionesTenantTecErrores.Invalido("detalle de una excepción de dominio"),
                     Error.Crear("Otro.Fallo", "x"),
                     Error.Crear("Autorizacion.BreakGlassSinCaminoDeEscritura", "Sesión break-glass: no hay camino de escritura en este contexto."),
                     Error.Crear("Autorizacion.CodigoNuevoSinRecurso", "mensaje interno"),
                     Error.Crear("Contexto.OtroCodigo", "mensaje interno"),
                 })
        {
            (await Con(error)).Should().Be(new RespuestaRetiradaTec(ResultadoRetiradaTec.Fallo), error.Codigo);
        }
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_adaptador_dice_que_puede_retirar_solo_con_cuenta_propia_administradora(bool cuentaPropia)
    {
        var mediador = new MediadorFijo(quienLee: new QuienLeeDto(null, [], cuentaPropia));

        (await Adaptador(mediador).PuedeRetirarAsync()).Should().Be(cuentaPropia);

        mediador.Recibidos.Should().ContainSingle().Which.Should().BeOfType<ObtenerQuienLeeQuery>();
    }

    [Fact]
    public async Task El_adaptador_no_deja_retirar_si_la_Query_no_deja_ver_nada()
    {
        (await Adaptador(new MediadorFijo(quienLee: null)).PuedeRetirarAsync()).Should().BeFalse();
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
    private sealed class MediadorFijo(
        AsignacionesContratoTecDto? detalle = null,
        Result<IReadOnlyList<Guid>>? alAsignar = null,
        Result? alRetirar = null,
        QuienLeeDto? quienLee = null,
        bool fallaLectura = false) : IMediator
    {
        public List<object> Recibidos { get; } = [];
        public AsignacionesContratoTecDto? Detalle { get; set; } = detalle;
        public QuienLeeDto? QuienLee { get; set; } = quienLee;
        public PlanDocumentalTecDto? Plan { get; set; }
        public DescargaFormularioCentroTec? Descarga { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Recibidos.Add(request);
            object? respuesta = request switch
            {
                ObtenerAsignacionesContratoTecQuery => Detalle,
                ObtenerPlanDocumentalTecQuery => Plan,
                GenerarFormularioCentroTecCommand => Descarga is { } descarga
                    ? Result.Exito(descarga)
                    : Result.Fallo<DescargaFormularioCentroTec>(FormularioCentroErrores.NoDisponible),
                AsignarTrabajadoresContratoAccesoCommand => alAsignar,
                RetirarTrabajadorContratoAccesoCommand => alRetirar,
                ObtenerQuienLeeQuery when fallaLectura => throw new InvalidOperationException("Fallo de lectura"),
                ObtenerQuienLeeQuery => QuienLee,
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
