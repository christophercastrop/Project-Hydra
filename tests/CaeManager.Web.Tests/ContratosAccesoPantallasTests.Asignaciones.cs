using System.Collections;
using System.Globalization;
using System.Resources;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Plataforma;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CaeManager.Web.Tests;

public partial class ContratosAccesoPantallasTests
{
    private const string Panel = "[data-pieza=asignaciones]";
    private const string CabeceraAsignaciones = Panel + " thead input[type=checkbox]";
    private const string Dialogo = "[role=dialog]";
    private static readonly DateTime Asignada = new(2026, 12, 9, 8, 0, 0, DateTimeKind.Utc);

    private static AsignacionContratoAccesoDto Asignacion(string nombre,
        EstadoAsignacionTrabajadorContrato estado = EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, int dias = 0) =>
        new(Guid.NewGuid(), Guid.NewGuid(), nombre, "Sanz", "12345678Z", estado, CentroId, Asignada.AddDays(-dias),
            estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar ? null : Asignada.AddDays(1));

    private static string FilaAsignacion(AsignacionContratoAccesoDto fila) => $"tr[data-asignacion='{fila.AsignacionId}']";

    private async Task<IRenderedComponent<ContratoAccesoDetalle>> TrabajadoresAsync(MediadorDePrueba mediador)
    {
        if (mediador.Contratos.Count == 0) mediador.Contratos = [Contrato()];
        Preparar(mediador);
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
        await cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Trabajadores")).ClickAsync(new MouseEventArgs());
        cut.WaitForState(() => cut.FindAll(Panel).Count == 1 && !cut.Markup.Contains("esqueleto-lista"));
        return cut;
    }

    private static async Task CambiarSeleccionAsync(IRenderedComponent<ContratoAccesoDetalle> cut, string selector, bool marcada = true)
    {
        await cut.Find(selector).ChangeAsync(marcada);
        cut.WaitForState(() => cut.Find(selector).HasAttribute("checked") == marcada);
    }

    private static Task PulsarAsignacionAsync(IRenderedComponent<ContratoAccesoDetalle> cut, string texto, string zona = Panel) =>
        cut.FindAll($"{zona} button").Single(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());

    [Fact]
    public async Task Asignaciones_muestra_fechas_contador_filtros_y_documento_para_cotejar_sin_exponer_rechazos()
    {
        var pendiente = Asignacion("Ana") with { EmpresaEmpleadora = "Talleres", ReferenciaEmpleadora = "12a38194" };
        var confirmada = Asignacion("Sara", EstadoAsignacionTrabajadorContrato.Confirmada)
            with
        { EmpresaEmpleadora = "Talleres", ReferenciaEmpleadora = "b6508202" };
        var rechazada = Asignacion("Eva", EstadoAsignacionTrabajadorContrato.Rechazada) with { Dni = "00000001R" };
        var cut = await TrabajadoresAsync(new() { Asignaciones = [rechazada, confirmada, pendiente] });

        cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("1 Por decidir");
        cut.Find("[data-pieza=kpis-contrato]").TextContent.Should().Contain("10 por Empresa contratista").And.Contain("Asignadas por Montajes Moncayo S.L.");
        cut.Find(Panel).TextContent.Should().Contain("Asignaciones confirmadas · 1").And.NotContain("Asignar Trabajadores");
        cut.FindAll($"{Panel} tbody input").Should().ContainSingle();
        cut.FindAll(CabeceraAsignaciones).Should().ContainSingle();
        cut.Find(FilaAsignacion(pendiente)).TextContent.Should().Contain("Ana Sanz").And.Contain("Pendiente de confirmar")
            .And.Contain("Asignada el 09/12/2026").And.Contain("Talleres (12a38194)").And.Contain("12345678Z");
        cut.Find(FilaAsignacion(confirmada)).TextContent.Should().Contain("12345678Z").And.Contain("Talleres (b6508202)").And.Contain("Confirmada el 10/12/2026");
        cut.Find(FilaAsignacion(rechazada)).TextContent.Should().Contain("Rechazada el 10/12/2026").And.NotContain("678Z");
        cut.FindAll($"{FilaAsignacion(rechazada)} button").Should().BeEmpty();
        cut.Markup.Should().NotContain("00000001R");

        await CambiarSeleccionAsync(cut, $"{FilaAsignacion(pendiente)} input");
        await PulsarAsignacionAsync(cut, "Quitar selección");
        await PulsarAsignacionAsync(cut, "Rechazadas 1");
        cut.FindAll($"{Panel} tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain("Eva Sanz");
    }

    [Fact]
    public async Task La_cabecera_selecciona_solo_pendientes_visibles_y_refleja_la_seleccion_parcial()
    {
        var modulo = JSInterop.SetupModule("./js/seleccion-asignaciones.js");
        modulo.SetupVoid("sincronizarCabecera", _ => true).SetVoidResult();
        var ana = Asignacion("Ana");
        var cut = await TrabajadoresAsync(new()
        {
            Asignaciones = [ana, Asignacion("Eva"),
            Asignacion("Sara", EstadoAsignacionTrabajadorContrato.Confirmada),
            Asignacion("Luz", EstadoAsignacionTrabajadorContrato.Rechazada)]
        });

        cut.Find(CabeceraAsignaciones).GetAttribute("aria-checked").Should().Be("false");
        await CambiarSeleccionAsync(cut, $"{FilaAsignacion(ana)} input");
        cut.Find(CabeceraAsignaciones).GetAttribute("aria-checked").Should().Be("mixed");
        cut.Find(CabeceraAsignaciones).GetAttribute("aria-label").Should().Be("Seleccionar todas las asignaciones por decidir (1 de 2 seleccionadas)");
        cut.WaitForAssertion(() => modulo.Invocations["sincronizarCabecera"].Should().ContainSingle());
        await CambiarSeleccionAsync(cut, CabeceraAsignaciones);
        cut.Find(CabeceraAsignaciones).HasAttribute("checked").Should().BeTrue();
        cut.Find(CabeceraAsignaciones).GetAttribute("aria-checked").Should().Be("true");
        cut.FindAll($"{Panel} tbody input[checked]").Should().HaveCount(2);
        cut.Find(Panel).TextContent.Should().Contain("2 asignaciones seleccionadas");
        await CambiarSeleccionAsync(cut, CabeceraAsignaciones, marcada: false);
        cut.FindAll($"{Panel} input[checked]").Should().BeEmpty();
        await PulsarAsignacionAsync(cut, "Confirmadas 1");
        cut.FindAll($"{Panel} input").Should().BeEmpty();
        await PulsarAsignacionAsync(cut, "Por decidir 2");
        await CambiarSeleccionAsync(cut, CabeceraAsignaciones);
        await PulsarAsignacionAsync(cut, "Rechazadas 1");
        cut.Find(Panel).TextContent.Should().NotContain("seleccionadas");
        cut.FindAll($"{Panel} input").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_falla_el_modulo_visual_se_conservan_la_seleccion_y_el_estado_accesible()
    {
        var modulo = JSInterop.SetupModule("./js/seleccion-asignaciones.js");
        modulo.SetupVoid("sincronizarCabecera", _ => true).SetException(new JSException("fallo simulado"));
        var ana = Asignacion("Ana");
        var cut = await TrabajadoresAsync(new() { Asignaciones = [ana, Asignacion("Eva")] });

        await CambiarSeleccionAsync(cut, $"{FilaAsignacion(ana)} input");
        cut.WaitForAssertion(() => modulo.Invocations["sincronizarCabecera"].Should().ContainSingle());
        cut.Find(CabeceraAsignaciones).GetAttribute("aria-checked").Should().Be("mixed");
        await CambiarSeleccionAsync(cut, CabeceraAsignaciones);
        cut.FindAll($"{Panel} tbody input[checked]").Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Confirmar_una_sin_dialogo_relee_el_contrato_y_habilita_emitir_solo_con_la_nueva_lectura_de_credenciales(bool puedeEmitir)
    {
        var ana = Asignacion("Ana");
        var mediador = new MediadorDePrueba { Asignaciones = [ana] };
        mediador.DecidirAsync = _ =>
        {
            mediador.Asignaciones = [ana with { Estado = EstadoAsignacionTrabajadorContrato.Confirmada }];
            mediador.Credenciales = new(true, Asignada,
                [new(Guid.NewGuid(), ana.TrabajadorId, "Ana Sanz", true, null, null, puedeEmitir, false, false)]);
            return Task.FromResult(Result.Exito(ResultadoDecisionAsignacionTrabajador.Confirmada));
        };
        var cut = await TrabajadoresAsync(mediador);
        cut.FindAll("[data-trabajador]").Should().BeEmpty();

        await PulsarAsignacionAsync(cut, "Confirmar asignación");

        mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().Should().ContainSingle().Which.Should().Be(
            new DecidirAsignacionTrabajadorCommand(ContratoId, ana.AsignacionId, DecisionAsignacionTrabajador.Confirmar, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar));
        cut.WaitForAssertion(() => cut.Find($"tr[data-trabajador='{ana.TrabajadorId}'] button").HasAttribute("disabled").Should().Be(!puedeEmitir));
        cut.FindAll(Dialogo).Should().BeEmpty();
        cut.Find(Panel).TextContent.Should().Contain("Has confirmado la asignación de Ana Sanz").And.Contain("No tienes asignaciones por decidir");
        cut.FindAll("[role=tab] .pestanas-contador").Should().BeEmpty();
        if (puedeEmitir)
        {
            await PulsarAsignacionAsync(cut, "Emitir credencial", "[data-pieza=credenciales-contrato]");
            cut.Find(Dialogo).TextContent.Should().Contain("Ana Sanz");
        }
    }

    [Fact]
    public async Task Confirmar_desde_la_ficha_solicita_el_recuento_del_menu()
    {
        var contador = new ContadorMenuDePrueba();
        Services.AddSingleton<IContadorAsignacionesPendientesMenu>(contador);
        Services.AddScoped<RefrescoContadoresMenu>();
        var cut = await TrabajadoresAsync(new MediadorDePrueba
        {
            Asignaciones = [Asignacion("Ana")],
            DecidirAsync = _ => Task.FromResult(Result.Exito(ResultadoDecisionAsignacionTrabajador.Confirmada))
        });
        var publicados = new List<int?>();
        Services.GetRequiredService<RefrescoContadoresMenu>().Actualizado += publicados.Add;

        await PulsarAsignacionAsync(cut, "Confirmar asignación");

        publicados.Should().Equal((int?)1);
    }

    [Fact]
    public async Task Confirmar_varias_continua_tras_una_retirada_y_cuenta_solo_las_confirmadas_por_esta_operacion()
    {
        var ana = Asignacion("Ana");
        var eva = Asignacion("Eva", dias: 1);
        var sara = Asignacion("Sara", dias: 2);
        var mediador = new MediadorDePrueba { Asignaciones = [ana, eva, sara] };
        mediador.DecidirAsync = c =>
        {
            mediador.Asignaciones = [ana with { Estado = EstadoAsignacionTrabajadorContrato.Confirmada },
                sara with { Estado = EstadoAsignacionTrabajadorContrato.Confirmada }];
            return Task.FromResult(c.AsignacionId == eva.AsignacionId
                ? Result.Fallo<ResultadoDecisionAsignacionTrabajador>(DecisionAsignacionTrabajadorErrores.Retirada)
                : Result.Exito(ResultadoDecisionAsignacionTrabajador.Confirmada));
        };
        var cut = await TrabajadoresAsync(mediador);
        foreach (var fila in new[] { sara, eva, ana }) await CambiarSeleccionAsync(cut, $"{FilaAsignacion(fila)} input");
        await PulsarAsignacionAsync(cut, "Confirmar 3 asignaciones");
        cut.Find(Dialogo).TextContent.Should().Contain("Cada asignación se confirma por separado");
        await PulsarAsignacionAsync(cut, "Confirmar 3 asignaciones", Dialogo);

        mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().Select(c => c.AsignacionId)
            .Should().Equal(ana.AsignacionId, eva.AsignacionId, sara.AsignacionId);
        cut.Find(Panel).TextContent.Should().Contain("Has confirmado 2 de 3").And.Contain("Eva Sanz").And.Contain("ya retiró");
        cut.Find($"{Panel} [role=status]").TextContent.Should().Contain("Has confirmado 2 de 3").And.NotContain("ya retiró");
        cut.Find($"{Panel} .alerta-formulario-panel[role=alert]").TextContent.Should().Contain("Eva Sanz").And.Contain("ya retiró").And.NotContain("Has confirmado");
        cut.FindAll(FilaAsignacion(eva)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar)]
    [InlineData(EstadoAsignacionTrabajadorContrato.Confirmada)]
    public async Task El_rechazo_individual_avisa_de_sus_consecuencias_y_no_pide_motivo(EstadoAsignacionTrabajadorContrato estado)
    {
        var ana = Asignacion("Ana", estado);
        var mediador = new MediadorDePrueba { Asignaciones = [ana] };
        mediador.DecidirAsync = _ =>
        {
            mediador.Asignaciones = [ana with { Estado = EstadoAsignacionTrabajadorContrato.Rechazada }];
            return Task.FromResult(Result.Exito(ResultadoDecisionAsignacionTrabajador.Rechazada));
        };
        var cut = await TrabajadoresAsync(mediador);
        if (estado == EstadoAsignacionTrabajadorContrato.Confirmada)
        {
            await cut.Find($"{Panel} [aria-haspopup=menu]").ClickAsync(new MouseEventArgs());
            cut.Find($"{Panel} .menu-acciones-compacto [role=menu].menu-acciones-panel-compacto").TextContent.Should().Contain("Rechazar asignación");
        }
        else
            cut.Find($"{Panel} .boton-fantasma-destructivo").TextContent.Should().Contain("Rechazar asignación");
        await PulsarAsignacionAsync(cut, "Rechazar asignación");
        cut.Find($"{Dialogo} .modal-sobretitulo").TextContent.Should().Be(
            estado == EstadoAsignacionTrabajadorContrato.Confirmada ? "Asignación confirmada" : "No se puede confirmar después");
        cut.Find($"{Dialogo} .boton-destructivo").TextContent.Should().Contain("Rechazar asignación");
        cut.Find(Dialogo).TextContent.Should().Contain("No se le indica ningún motivo");
        if (estado == EstadoAsignacionTrabajadorContrato.Confirmada)
            cut.Find(Dialogo).TextContent.Should().Contain("Dejarás de ver sus documentos");
        cut.FindAll($"{Dialogo} input, {Dialogo} textarea").Should().BeEmpty();
        await PulsarAsignacionAsync(cut, "Rechazar asignación", Dialogo);
        mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().Should().ContainSingle().Which.Should().Be(
            new DecidirAsignacionTrabajadorCommand(ContratoId, ana.AsignacionId, DecisionAsignacionTrabajador.Rechazar, estado));
        cut.Find(FilaAsignacion(ana)).TextContent.Should().Contain("Rechazada").And.NotContain("678Z");
    }

    [Fact]
    public async Task Si_el_estado_cambio_con_el_dialogo_abierto_se_envia_el_visto_se_explica_y_se_relee()
    {
        var ana = Asignacion("Ana");
        var mediador = new MediadorDePrueba { Asignaciones = [ana] };
        mediador.DecidirAsync = _ => Task.FromResult(Result.Fallo<ResultadoDecisionAsignacionTrabajador>(
            DecisionAsignacionTrabajadorErrores.EstadoCambiado));
        var cut = await TrabajadoresAsync(mediador);
        await PulsarAsignacionAsync(cut, "Rechazar asignación");
        mediador.Asignaciones = [ana with { Estado = EstadoAsignacionTrabajadorContrato.Confirmada, DecididaEnUtc = Asignada.AddDays(1) }];
        await PulsarAsignacionAsync(cut, "Rechazar asignación", Dialogo);

        mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().Should().ContainSingle()
            .Which.EstadoVisto.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        cut.FindAll(Dialogo).Should().BeEmpty();
        cut.Find($"{Panel} [role=alert]").TextContent.Should().Contain("Ana Sanz").And.Contain("ha cambiado mientras la tenías en pantalla");
        cut.Find(FilaAsignacion(ana)).TextContent.Should().Contain("Confirmada el 10/12/2026");
    }

    [Fact]
    public async Task Si_cambio_el_equipo_se_explica_esa_causa_y_no_la_del_estado()
    {
        var mediador = new MediadorDePrueba { Asignaciones = [Asignacion("Ana")] };
        mediador.DecidirAsync = _ => Task.FromResult(Result.Fallo<ResultadoDecisionAsignacionTrabajador>(
            DecisionAsignacionTrabajadorErrores.CambioDeEquipo));
        var cut = await TrabajadoresAsync(mediador);
        await PulsarAsignacionAsync(cut, "Confirmar asignación");

        cut.Find($"{Panel} [role=alert]").TextContent.Should().Contain("El equipo ha cambiado")
            .And.NotContain("mientras la tenías en pantalla");
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Cancelado)]
    [InlineData(EstadoContratoAcceso.Finalizado)]
    [InlineData(EstadoContratoAcceso.Rechazado)]
    public async Task Un_contrato_cerrado_se_lee_sin_acciones_de_decision(EstadoContratoAcceso estado)
    {
        var mediador = new MediadorDePrueba { Contratos = [Contrato(estado)], Asignaciones = [Asignacion("Ana")] };
        var cut = await TrabajadoresAsync(mediador);
        mediador.Enviadas.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().ContainSingle();
        cut.Find(Panel).TextContent.Should().Contain("El contrato está cerrado").And.NotContain("aún no ha asignado");
        cut.Find(Panel).TextContent.Should().NotContain("Ana Sanz");
        cut.FindAll($"{Panel} tbody button, {Panel} input").Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Activo, -1, 1, true)]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, 0, 1, false)]
    [InlineData(EstadoContratoAcceso.Suspendido, -1, 1, false)]
    [InlineData(EstadoContratoAcceso.Activo, 1, 2, false)]
    [InlineData(EstadoContratoAcceso.Activo, -2, -1, false)]
    [InlineData(EstadoContratoAcceso.Cancelado, -1, 1, false)]
    [InlineData(EstadoContratoAcceso.Finalizado, -2, -1, false)]
    [InlineData(EstadoContratoAcceso.Rechazado, -1, 1, false)]
    public async Task Toda_lista_vacia_es_neutra_sin_cifras_ni_alta(EstadoContratoAcceso estado, int inicio, int fin, bool vigente)
    {
        var hoy = DiaDeNegocio.Hoy();
        var contrato = Contrato(estado, inicio: hoy.AddDays(inicio), fin: hoy.AddDays(fin)) with { VigenteHoy = vigente };
        var mediador = new MediadorDePrueba { Contratos = [contrato], Asignaciones = [] };
        var cut = await TrabajadoresAsync(mediador);
        mediador.Enviadas.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().ContainSingle();
        cut.Find($"{Panel} h3").TextContent.Should().Be("No hay asignaciones que mostrar");
        cut.FindAll($"{Panel} p").Select(p => p.TextContent).Should().Equal("Cuando haya asignaciones que puedas decidir, aparecerán aquí.");
        cut.Find(Panel).TextContent.Should().NotContain("aún no ha asignado").And.NotContain("Asignar Trabajadores").And.NotContain("0");
        cut.FindAll("[data-pieza=kpis-contrato], [role=tab] .pestanas-contador").Should().BeEmpty();
        cut.FindAll($"{Panel} tbody button, {Panel} input").Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_capacidad_la_consulta_nula_no_se_confunde_con_una_lista_vacia()
    {
        var cut = await TrabajadoresAsync(new() { Asignaciones = null });
        cut.Find(Panel).TextContent.Should().Contain("No puedes consultar").And.NotContain("aún no ha asignado")
            .And.NotContain("No hay asignaciones que mostrar");
        cut.FindAll($"{Panel} button, {Panel} input").Should().BeEmpty();
    }

    [Fact]
    public async Task El_rol_Consulta_no_solicita_ni_muestra_asignaciones()
    {
        this.ConRolDeEscritura(Roles.Consulta);
        var mediador = new MediadorDePrueba { Asignaciones = [Asignacion("Ana")] };
        var cut = await TrabajadoresAsync(mediador);
        mediador.Enviadas.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().BeEmpty();
        cut.Find(Panel).TextContent.Should().Contain("No puedes consultar").And.NotContain("Ana Sanz");
        cut.FindAll($"{Panel} button, {Panel} input").Should().BeEmpty();
    }

    [Fact]
    public async Task Mientras_carga_se_ve_el_esqueleto_y_una_lectura_fallida_se_puede_reintentar()
    {
        var lectura = new TaskCompletionSource<IReadOnlyList<AsignacionContratoAccesoDto>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mediador = Preparar(new MediadorDePrueba { Contratos = [Contrato()], LeerAsignacionesAsync = () => lectura.Task });
        var cut = Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId));
        cut.Markup.Should().Contain("esqueleto-lista");
        lectura.SetException(new InvalidOperationException("detalle interno"));
        Cargada(cut);
        await cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Trabajadores")).ClickAsync(new MouseEventArgs());
        cut.Find(Panel).TextContent.Should().Contain("No se pudieron cargar las asignaciones").And.NotContain("detalle interno");
        mediador.LeerAsignacionesAsync = null;
        mediador.Asignaciones = [Asignacion("Ana")];
        await cut.Find($"{Panel} button").ClickAsync(new MouseEventArgs());
        cut.Find(Panel).TextContent.Should().Contain("Ana Sanz");
    }

    [Fact]
    public async Task Un_doble_clic_solo_envia_una_decision_y_si_ya_se_confirmo_lo_dice_y_relee()
    {
        var enviado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var espera = new TaskCompletionSource<Result<ResultadoDecisionAsignacionTrabajador>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ana = Asignacion("Ana");
        var mediador = new MediadorDePrueba
        {
            Asignaciones = [ana],
            DecidirAsync = _ =>
        {
            enviado.TrySetResult();
            return espera.Task;
        }
        };
        var cut = await TrabajadoresAsync(mediador);
        var primero = PulsarAsignacionAsync(cut, "Confirmar asignación");
        await enviado.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cut.Find($"{FilaAsignacion(ana)} button").HasAttribute("disabled").Should().BeTrue();
        var segundo = PulsarAsignacionAsync(cut, "Confirmar asignación");
        mediador.Asignaciones = [ana with { Estado = EstadoAsignacionTrabajadorContrato.Confirmada }];
        espera.SetResult(Result.Exito(ResultadoDecisionAsignacionTrabajador.SinCambios));
        await Task.WhenAll(primero, segundo);

        mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().Should().ContainSingle();
        cut.Find(Panel).TextContent.Should().Contain("ya estaba confirmada").And.NotContain("Has confirmado");
        cut.Find(FilaAsignacion(ana)).TextContent.Should().Contain("12345678Z");
    }

    [Fact]
    public async Task Cambiar_de_pestana_con_una_decision_sin_respuesta_no_permite_repetirla()
    {
        var enviado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var espera = new TaskCompletionSource<Result<ResultadoDecisionAsignacionTrabajador>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ana = Asignacion("Ana");
        var eva = Asignacion("Eva");
        var mediador = new MediadorDePrueba
        {
            Asignaciones = [ana, eva],
            DecidirAsync = _ =>
            {
                enviado.TrySetResult();
                return espera.Task;
            },
        };
        var cut = await TrabajadoresAsync(mediador);
        var envio = cut.Find($"{FilaAsignacion(ana)} button").ClickAsync(new MouseEventArgs());
        await enviado.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // El mediador señala el envío antes de que Blazor haya terminado de pintar el bloqueo.
        // La lectura de Requerimientos también actualiza el aviso de la ficha.
        cut.WaitForAssertion(() => cut.Find(Panel).GetAttribute("aria-busy").Should().Be("true"));
        await cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Requerimientos")).ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Find("[data-pieza=tabla-requerimientos]").TextContent.Should().Contain("Seguro"));
        cut.FindAll(Panel).Should().BeEmpty();
        await cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Trabajadores")).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find(FilaAsignacion(ana)));
        cut.Find($"{FilaAsignacion(ana)} button").HasAttribute("disabled").Should().BeTrue("la decisión sigue sin respuesta");
        cut.Find(Panel).GetAttribute("aria-busy").Should().Be("true");

        mediador.Asignaciones = [ana with { Estado = EstadoAsignacionTrabajadorContrato.Confirmada }, eva];
        espera.SetResult(Result.Exito(ResultadoDecisionAsignacionTrabajador.Confirmada));
        await envio;

        cut.WaitForAssertion(() => cut.Find(Panel).GetAttribute("aria-busy").Should().Be("false"));
        cut.Find($"{FilaAsignacion(eva)} button").HasAttribute("disabled").Should().BeFalse();
        mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task Con_el_limite_lleno_el_servidor_impide_confirmar_y_la_pantalla_lo_dice_sin_ofrecer_superarlo()
    {
        var ana = Asignacion("Ana");
        var mediador = new MediadorDePrueba
        {
            Contratos = [Contrato() with { CupoTrabajadores = 1 }],
            Asignaciones = [ana, Asignacion("Eva", EstadoAsignacionTrabajadorContrato.Confirmada)],
            DecidirAsync = _ => Task.FromResult(Result.Fallo<ResultadoDecisionAsignacionTrabajador>(
                DecisionAsignacionTrabajadorErrores.SuperaCupo)),
        };
        var cut = await TrabajadoresAsync(mediador);
        await PulsarAsignacionAsync(cut, "Confirmar asignación");

        mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().Should().ContainSingle();
        cut.FindAll(Dialogo).Should().BeEmpty();
        cut.Find($"{Panel} [role=alert]").TextContent.Should().Contain("Ana Sanz").And.Contain("ha llegado a su límite de Trabajadores");
    }

    [Fact]
    public async Task Un_cierre_del_contrato_invalida_el_dialogo_anterior_y_actualiza_la_ficha()
    {
        var mediador = new MediadorDePrueba
        {
            Contratos = [Contrato()],
            Asignaciones = [Asignacion("Ana"), Asignacion("Eva")],
        };
        var cut = await TrabajadoresAsync(mediador);
        await CambiarSeleccionAsync(cut, CabeceraAsignaciones);
        await PulsarAsignacionAsync(cut, "Confirmar 2 asignaciones");
        mediador.Contratos = [Contrato() with { Estado = EstadoContratoAcceso.Finalizado }];
        mediador.Asignaciones = [];
        await PulsarAsignacionAsync(cut, "Confirmar 2 asignaciones", Dialogo);

        mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().Should().BeEmpty();
        cut.FindAll(Dialogo).Should().BeEmpty();
        cut.Find(Panel).TextContent.Should().Contain("El contrato está cerrado")
            .And.NotContain("Ana Sanz").And.NotContain("aún no ha asignado");
        cut.FindAll("[data-pieza=kpis-contrato]").Should().BeEmpty();
        cut.FindAll($"{Panel} tbody button, {Panel} input").Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fallo_al_comprobar_el_contrato_no_envia_la_decision_ni_deja_su_resultado_en_duda()
    {
        var contrato = Contrato();
        var lecturas = 0;
        var mediador = new MediadorDePrueba
        {
            Contratos = [contrato],
            Asignaciones = [Asignacion("Ana")],
            LeerContratoAsync = _ => ++lecturas == 2 ? throw new InvalidOperationException("detalle interno")
                : Task.FromResult<ContratoAccesoDto?>(contrato),
        };
        var cut = await TrabajadoresAsync(mediador);
        await PulsarAsignacionAsync(cut, "Confirmar asignación");

        mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().Should().BeEmpty();
        cut.Find($"{Panel} [role=alert]").TextContent.Should().Contain("Ana Sanz").And.Contain("No se ha cambiado nada")
            .And.NotContain("si se ha guardado").And.NotContain("detalle interno");
        lecturas.Should().Be(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_respuesta_incierta_no_afirma_que_se_deshizo_la_operacion_ni_muestra_el_error_interno(bool sinConfirmacion)
    {
        var ana = Asignacion("Ana");
        var mediador = new MediadorDePrueba { Asignaciones = [ana] };
        mediador.DecidirAsync = _ =>
        {
            mediador.Asignaciones = [ana with { Estado = EstadoAsignacionTrabajadorContrato.Confirmada }];
            throw sinConfirmacion
                ? new ConfirmacionDeComandoInciertaException(new TimeoutException("detalle interno"))
                : new InvalidOperationException("detalle interno");
        };
        var cut = await TrabajadoresAsync(mediador);
        await PulsarAsignacionAsync(cut, "Confirmar asignación");
        mediador.Enviadas.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().HaveCount(2);
        cut.Find(Panel).TextContent.Should().Contain("No hemos podido comprobar").And.Contain("12345678Z")
            .And.NotContain("detalle interno").And.NotContain("No se ha cambiado nada");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task El_resultado_sobrevive_al_fallo_de_relectura_y_al_reintento(bool fallaFicha, bool exito)
    {
        var ana = Asignacion("Ana");
        var contrato = Contrato();
        var fallar = false;
        var mediador = new MediadorDePrueba
        {
            LeerContratoAsync = _ => fallar && fallaFicha ? throw new InvalidOperationException() : Task.FromResult<ContratoAccesoDto?>(contrato),
            LeerAsignacionesAsync = () => fallar && !fallaFicha ? throw new InvalidOperationException()
                : Task.FromResult<IReadOnlyList<AsignacionContratoAccesoDto>?>([ana]),
            DecidirAsync = _ =>
            {
                fallar = true;
                return Task.FromResult(exito ? Result.Exito(ResultadoDecisionAsignacionTrabajador.Confirmada)
                    : Result.Fallo<ResultadoDecisionAsignacionTrabajador>(DecisionAsignacionTrabajadorErrores.Retirada));
            },
        };
        var cut = await TrabajadoresAsync(mediador);
        await PulsarAsignacionAsync(cut, "Confirmar asignación");

        var mensaje = exito ? "Has confirmado la asignación de Ana Sanz" : "ya retiró esta asignación";
        cut.FindAll(Panel).Should().HaveCount(fallaFicha ? 0 : 1);
        cut.FindAll(exito ? "[role=status]" : "[role=alert]").Should().Contain(e => e.TextContent.Contains(mensaje));
        fallar = false;
        await PulsarAsignacionAsync(cut, "Reintentar", ".contenedor-pagina");
        cut.WaitForAssertion(() => cut.Find($"{Panel} [role={(exito ? "status" : "alert")}]").TextContent.Should().Contain(mensaje));
        cut.Find(FilaAsignacion(ana)).TextContent.Should().Contain("Ana Sanz");
        mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_aviso_del_bloque_espera_a_la_relectura_y_omite_el_total_si_es_nula(bool nula)
    {
        var iniciada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lectura = new TaskCompletionSource<IReadOnlyList<AsignacionContratoAccesoDto>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ana = Asignacion("Ana");
        var eva = Asignacion("Eva");
        var mediador = new MediadorDePrueba
        {
            Contratos = [Contrato() with { CupoTrabajadores = 20 }],
            Asignaciones = [ana, eva],
            DecidirAsync = _ => Task.FromResult(Result.Exito(ResultadoDecisionAsignacionTrabajador.Confirmada)),
        };
        var cut = await TrabajadoresAsync(mediador);
        await CambiarSeleccionAsync(cut, CabeceraAsignaciones);
        await PulsarAsignacionAsync(cut, "Confirmar 2 asignaciones");
        mediador.LeerAsignacionesAsync = () =>
        {
            iniciada.TrySetResult();
            return lectura.Task;
        };
        var confirmacion = PulsarAsignacionAsync(cut, "Confirmar 2 asignaciones", Dialogo);

        const string aviso = Panel + " [role=status][aria-live=polite]";
        await iniciada.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cut.WaitForAssertion(() => cut.Find(aviso).TextContent.Trim().Should().Be("Has confirmado 2 asignaciones."));
        lectura.SetResult(nula ? null : [ana with { Estado = EstadoAsignacionTrabajadorContrato.Confirmada },
            eva with { Estado = EstadoAsignacionTrabajadorContrato.Confirmada },
            Asignacion("Sara", EstadoAsignacionTrabajadorContrato.Confirmada)]);
        await confirmacion;

        cut.Find(aviso).TextContent.Trim().Should().Be(nula
            ? "Has confirmado 2 asignaciones."
            : "Has confirmado 2 asignaciones. Quedan 3 confirmadas.");
        if (nula) cut.Find(Panel).TextContent.Should().Contain("No puedes consultar las asignaciones");
    }

    /// <summary>Si la relectura solo falla, el resultado se conserva: <see cref="El_resultado_sobrevive_al_fallo_de_relectura_y_al_reintento"/>.</summary>
    [Fact]
    public async Task Si_el_contrato_ya_no_se_ve_tampoco_queda_el_resultado_de_la_ultima_decision()
    {
        var mediador = new MediadorDePrueba
        {
            Asignaciones = [Asignacion("Ana")],
            DecidirAsync = _ => Task.FromResult(Result.Exito(ResultadoDecisionAsignacionTrabajador.Confirmada)),
        };
        var cut = await TrabajadoresAsync(mediador);
        await PulsarAsignacionAsync(cut, "Confirmar asignación");
        cut.Find($"{Panel} [role=status]").TextContent.Should().Contain("Has confirmado la asignación de Ana Sanz", "control: el resultado estaba a la vista");

        mediador.Contratos = [];
        await PulsarAsignacionAsync(cut, "Actualizar la lista");

        cut.FindComponents<FichaNoEncontrada>().Should().ContainSingle();
        cut.Markup.Should().NotContain("Ana Sanz");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task El_exito_completo_solo_usa_el_total_releido_si_hay_filas(bool reintento, bool vacia)
    {
        var ana = Asignacion("Ana");
        var eva = Asignacion("Eva");
        var mediador = new MediadorDePrueba { Contratos = [Contrato() with { CupoTrabajadores = 20 }], Asignaciones = [ana, eva] };
        mediador.DecidirAsync = _ =>
        {
            if (reintento) mediador.LeerAsignacionesAsync = () => throw new InvalidOperationException();
            mediador.Asignaciones = vacia ? [] : [ana with { Estado = EstadoAsignacionTrabajadorContrato.Confirmada },
                eva with { Estado = EstadoAsignacionTrabajadorContrato.Confirmada },
                .. Enumerable.Range(1, 13).Select(i => Asignacion($"Otra {i}", EstadoAsignacionTrabajadorContrato.Confirmada))];
            return Task.FromResult(Result.Exito(ResultadoDecisionAsignacionTrabajador.Confirmada));
        };
        var cut = await TrabajadoresAsync(mediador);
        await CambiarSeleccionAsync(cut, CabeceraAsignaciones);
        await PulsarAsignacionAsync(cut, "Confirmar 2 asignaciones");
        await PulsarAsignacionAsync(cut, "Confirmar 2 asignaciones", Dialogo);

        if (reintento)
        {
            cut.Find($"{Panel} [role=status]").TextContent.Should().Contain("Has confirmado 2 asignaciones.").And.NotContain("Quedan");
            mediador.LeerAsignacionesAsync = null;
            await PulsarAsignacionAsync(cut, "Reintentar");
        }
        if (!vacia)
        {
            cut.Find($"{Panel} [role=status]").TextContent.Should().Contain("Has confirmado 2 asignaciones. Quedan 15 confirmadas.");
            mediador.Asignaciones = [];
            await PulsarAsignacionAsync(cut, "Actualizar la lista");
        }
        cut.Find($"{Panel} [role=status]").TextContent.Trim().Should().Be("Has confirmado 2 asignaciones.");
        cut.Find($"{Panel} h3").TextContent.Should().Be("No hay asignaciones que mostrar");
        cut.FindAll("[data-pieza=kpis-contrato]").Should().BeEmpty();
        mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().Should().HaveCount(2);
        cut.FindAll($"{Panel} [role=alert]").Should().BeEmpty();
    }

    [Theory]
    [InlineData("excepción")]
    [InlineData("exceso")]
    [InlineData("contexto")]
    [InlineData("centro")]
    [InlineData("fallo")]
    public async Task El_bloque_distingue_la_incertidumbre_del_fallo_y_solo_se_detiene_por_contexto_o_Centro_de_baja(string caso)
    {
        var ana = Asignacion("Ana");
        var eva = Asignacion("Eva", dias: 1);
        var sara = Asignacion("Sara", dias: 2);
        var mediador = new MediadorDePrueba
        {
            Asignaciones = [sara, eva, ana],
            DecidirAsync = c => Task.FromResult(c.AsignacionId != eva.AsignacionId
                ? Result.Exito(ResultadoDecisionAsignacionTrabajador.Confirmada)
                : Result.Fallo<ResultadoDecisionAsignacionTrabajador>(caso switch
                {
                    "excepción" => throw new InvalidOperationException("detalle interno"),
                    "exceso" => DecisionAsignacionTrabajadorErrores.SuperaCupo,
                    "contexto" => Error.Crear("Contexto.SeleccionObsoleta", "Contexto anterior"),
                    "centro" => DecisionAsignacionTrabajadorErrores.CentroDeBaja,
                    _ => Error.Crear("Asignacion.OtroFallo", "Revisa los datos."),
                })),
        };
        var cut = await TrabajadoresAsync(mediador);
        await CambiarSeleccionAsync(cut, CabeceraAsignaciones);
        await PulsarAsignacionAsync(cut, "Confirmar 3 asignaciones");
        await PulsarAsignacionAsync(cut, "Confirmar 3 asignaciones", Dialogo);

        var parar = caso is "contexto" or "centro";
        var enviadas = mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().ToArray();
        enviadas.Select(c => c.AsignacionId).Should().Equal(parar
            ? new[] { ana.AsignacionId, eva.AsignacionId } : new[] { ana.AsignacionId, eva.AsignacionId, sara.AsignacionId });
        cut.FindAll(Dialogo).Should().BeEmpty();
        var balance = cut.Find($"{Panel} [role=status]").TextContent;
        var alerta = cut.Find($"{Panel} [role=alert]").TextContent;
        if (caso == "excepción")
        {
            balance.Should().Contain("Hemos podido verificar 2 confirmaciones de las 3 asignaciones seleccionadas").And.NotContain("Has confirmado");
            alerta.Should().Contain("Eva Sanz").And.Contain("No hemos podido comprobar").And.NotContain("detalle interno");
            return;
        }
        balance.Should().Contain(parar ? "Has confirmado 1 de 3" : "Has confirmado 2 de 3").And.NotContain("Hemos podido verificar");
        alerta.Should().NotContain("No hemos podido comprobar");
        if (caso == "exceso")
            alerta.Should().Contain("Eva Sanz").And.Contain("ha llegado a su límite de Trabajadores");
        else if (caso == "contexto")
        {
            alerta.Should().Contain("Has cambiado de organización o de papel").And.Contain("Vuelve a cargar la página")
                .And.Contain("No se ha guardado esta decisión");
            cut.FindAll($"{Panel} tbody button:not([disabled]), {Panel} input").Should().BeEmpty();
        }
        else if (caso == "centro")
            alerta.Should().Contain("El Centro de este contrato está de baja").And.Contain("sí rechazarlos").And.NotContain("Eva Sanz");
        else
            alerta.Should().Contain("Eva Sanz").And.Contain("No se ha cambiado nada").And.Contain("Revisa los datos.");
    }

    [Theory]
    [InlineData("Tenant.Suspendido")]
    [InlineData("Comercial.SoloLectura")]
    [InlineData("Comercial.Suspendido")]
    public async Task El_bloque_se_detiene_con_un_solo_aviso_de_la_organizacion(string codigo)
    {
        const string motivo = "Contacta con nosotros para regularizar la cuenta.";
        var mediador = new MediadorDePrueba
        {
            Asignaciones = [Asignacion("Ana"), Asignacion("Eva")],
            DecidirAsync = _ => Task.FromResult(Result.Fallo<ResultadoDecisionAsignacionTrabajador>(Error.Crear(codigo, motivo))),
        };
        var cut = await TrabajadoresAsync(mediador);
        await CambiarSeleccionAsync(cut, CabeceraAsignaciones);
        await PulsarAsignacionAsync(cut, "Confirmar 2 asignaciones");
        await PulsarAsignacionAsync(cut, "Confirmar 2 asignaciones", Dialogo);

        mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().Should().ContainSingle();
        cut.FindAll($"{Panel} [role=alert], {Panel} [role=status]").Should().ContainSingle().Which.TextContent
            .Should().Be(motivo);
        cut.FindAll($"{Panel} tbody button:not([disabled]), {Panel} input").Should().BeEmpty();
    }

    [Theory]
    [InlineData(PapelActivo.Outbound)]
    [InlineData(PapelActivo.OperacionQueYaNoAutoriza)]
    public async Task La_denegacion_por_papel_conserva_la_indicacion_del_selector(PapelActivo papel)
    {
        var error = CriterioDePapel.ObtenerRechazoDeComando(papel, esInbound: true, esAutoservicio: false)!;
        var mediador = new MediadorDePrueba
        {
            Asignaciones = [Asignacion("Ana")],
            DecidirAsync = _ => Task.FromResult(Result.Fallo<ResultadoDecisionAsignacionTrabajador>(error)),
        };
        var cut = await TrabajadoresAsync(mediador);
        await PulsarAsignacionAsync(cut, "Confirmar asignación");

        cut.Find($"{Panel} [role=alert]").TextContent.Should().Be(error.Mensaje).And.Contain("selector");
        cut.FindAll($"{Panel} tbody button:not([disabled]), {Panel} input").Should().BeEmpty();
    }

    [Fact]
    public async Task Tras_la_denegacion_una_relectura_nula_no_promete_que_se_puedan_ver_las_asignaciones()
    {
        var mediador = new MediadorDePrueba { Asignaciones = [Asignacion("Ana")] };
        mediador.DecidirAsync = _ =>
        {
            mediador.Asignaciones = null;
            return Task.FromResult(Result.Fallo<ResultadoDecisionAsignacionTrabajador>(
                DecisionAsignacionTrabajadorErrores.SinActuarEnNombreDeOtro));
        };
        var cut = await TrabajadoresAsync(mediador);
        await PulsarAsignacionAsync(cut, "Confirmar asignación");

        mediador.Enviadas.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().HaveCount(2);
        cut.Find(Panel).TextContent.Should().Contain("No puedes consultar").And.Contain("ni desde un acceso de soporte")
            .And.NotContain("Puedes ver las asignaciones").And.NotContain("Ana Sanz");
        cut.FindAll($"{Panel} button, {Panel} input").Should().BeEmpty();
    }

    private sealed class SesionDeAsignaciones(CapacidadPrivilegio capacidad) : ISesionPrivilegiadaActual
    {
        private readonly SesionPrivilegiadaActiva? _sesion = new SesionPrivilegiadaActiva(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), capacidad, null);
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) => Task.FromResult(_sesion);
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) => Task.FromResult(_sesion);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("AutorizacionInbound.SinCapacidad", null)]
    [InlineData("Autorizacion.SoloLectura", null)]
    [InlineData("Autorizacion.SesionPrivilegiadaSoloLectura", CapacidadPrivilegio.SoporteLectura)]
    [InlineData("Autorizacion.BreakGlassSinCaminoDeEscritura", CapacidadPrivilegio.BreakGlass)]
    [InlineData("Autorizacion.ComandoFueraDelAprovisionamiento", CapacidadPrivilegio.Aprovisionamiento)]
    public async Task La_denegacion_del_comando_o_del_comportamiento_de_escritura_deja_las_acciones_deshabilitadas(
        string? codigo, CapacidadPrivilegio? capacidad)
    {
        var ana = Asignacion("Ana");
        var eva = Asignacion("Eva", dias: 1);
        var sara = Asignacion("Sara", EstadoAsignacionTrabajadorContrato.Confirmada);
        Result<ResultadoDecisionAsignacionTrabajador>? respuesta = null;
        async Task<Result<ResultadoDecisionAsignacionTrabajador>> DecidirAsync(DecidirAsignacionTrabajadorCommand comando)
        {
            if (capacidad is null)
                return Result.Fallo<ResultadoDecisionAsignacionTrabajador>(codigo is null
                    ? DecisionAsignacionTrabajadorErrores.SinActuarEnNombreDeOtro : Error.Crear(codigo, "Denegado"));

            var autorizacion = new AutorizacionEscrituraBehavior<DecidirAsignacionTrabajadorCommand, Result<ResultadoDecisionAsignacionTrabajador>>(
                new UsuarioActualFalso(), new SesionDeAsignaciones(capacidad.Value), new SeleccionEmpresaGestionadaDePrueba());
            respuesta = await autorizacion.Handle(comando, _ => throw new InvalidOperationException("No debe llegar al handler."), CancellationToken.None);
            return respuesta;
        }
        var mediador = new MediadorDePrueba
        {
            Asignaciones = [ana, eva, sara],
            DecidirAsync = DecidirAsync,
        };
        var cut = await TrabajadoresAsync(mediador);
        if (codigo is null)
            await PulsarAsignacionAsync(cut, "Confirmar asignación", FilaAsignacion(ana));
        else
        {
            await CambiarSeleccionAsync(cut, CabeceraAsignaciones);
            await PulsarAsignacionAsync(cut, "Confirmar 2 asignaciones");
            await PulsarAsignacionAsync(cut, "Confirmar 2 asignaciones", Dialogo);
        }
        if (capacidad is not null) respuesta!.Error.Codigo.Should().Be(codigo);
        cut.Find(Panel).TextContent.Should().Contain("Ana Sanz").And.NotContain("No hemos podido comprobar");
        cut.Find($"{Panel} [role=alert]").TextContent.Should().Contain("ni desde un acceso de soporte").And.Contain("pero no decidirlas");
        cut.FindAll($"{FilaAsignacion(ana)} button[disabled]").Select(b => b.TextContent.Trim())
            .Should().Equal("Confirmar asignación", "Rechazar asignación");
        cut.Find($"{FilaAsignacion(sara)} button[disabled]").TextContent.Should().Contain("Rechazar asignación");
        cut.FindAll($"{Panel} tbody button:not([disabled]), {Panel} input").Should().BeEmpty();
        mediador.Enviadas.OfType<DecidirAsignacionTrabajadorCommand>().Should().ContainSingle().Which.AsignacionId.Should().Be(ana.AsignacionId);
        mediador.Enviadas.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().HaveCount(2);
    }

    [Fact]
    public void Las_asignaciones_tienen_textos_en_ambos_idiomas_sin_recorrer_el_fallback_en_catalan()
    {
        var recursos = new ResourceManager(typeof(TextosContratosAcceso));
        var es = recursos.GetResourceSet(CultureInfo.GetCultureInfo("es-ES"), true, true)!;
        var ca = recursos.GetResourceSet(CultureInfo.GetCultureInfo("ca-ES"), true, false)!;
        var claves = es.Cast<DictionaryEntry>().Select(e => (string)e.Key).Where(k => k.StartsWith("Asig", StringComparison.Ordinal)).ToArray();
        claves.Should().Contain(new[] { "AsigConfirmar", "AsigRechazar", "AsigIncierta",
            "AsigContextoObsoleto", "AsigNoGuardada", "AsigSeleccionarTodas", "AsigFalloLecturaPrevia", "AsigPuedeVer",
            "AsigVacio", "AsigVacioTexto", "AsigEstadoCambiado", "AsigBloqueConfirmado", "AsigBloqueConTotal" });
        es.GetString("AsigFueraDeCurso").Should().BeNull();
        ca.GetString("AsigFueraDeCurso").Should().BeNull();
        es.GetString("AsigHechoConfirmar").Should().Be("Has confirmado la asignación de {0}.");
        ca.GetString("AsigHechoConfirmar").Should().Be("Has confirmat l’assignació de {0}.");
        foreach (var clave in claves)
        {
            es.GetString(clave).Should().NotBeNullOrWhiteSpace(clave);
            ca.GetString(clave).Should().NotBeNullOrWhiteSpace(clave);
        }
        ca.GetString("AsigRechazar").Should().Be("Rebutjar assignació");
        ca.GetString("AsigVacio").Should().Be("No hi ha assignacions per mostrar");
        ca.GetString("AsigVacioTexto").Should().Be("Quan hi hagi assignacions que puguis decidir, apareixeran aquí.");
        ca.GetString("AsigContextoObsoleto").Should().Be("Has canviat d’organització o de paper. No s’ha desat aquesta decisió. Torna a carregar la pàgina.");
    }
}
