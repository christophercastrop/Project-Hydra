using Bunit;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAsignacionesContratoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public sealed class RestablecerLecturaTenantTcePantallaTests : BunitContext
{
    public RestablecerLecturaTenantTcePantallaTests() => Services.AddScoped<AvisoAutorizacionUnica>();

    private static MediadorPorFuncion SinAsignaciones(Func<object, object?> responder) =>
        new(p => p is ObtenerAsignacionesSinContratoVisibleTecQuery ? Array.Empty<AsignacionSinContratoVisibleTecDto>() : responder(p));

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public void La_retirada_se_agrupa_por_Tenant_TCE_y_solo_se_ofrece_con_autoridad(bool propia, bool puedeRetirar, bool cambia)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        var primero = Guid.NewGuid();
        var segundo = Guid.NewGuid();
        var ana = Guid.NewGuid();
        var panorama = new QuienLeeDto(null,
        [
            new TenantTceQuienLeeDto(primero, "Nombre de otro contrato", DateTime.UtcNow, EstadoConfirmacionPar.Confirmado,
                0, null, [], EstadoLecturaTenantTce.RevocadaPorTi, Guid.NewGuid()),
            new TenantTceQuienLeeDto(segundo, null, null, EstadoConfirmacionPar.Confirmado,
                0, null, [], EstadoLecturaTenantTce.SinContratoEnVigor),
        ], propia);
        var fecha = new DateTime(2026, 7, 1, 23, 15, 10, DateTimeKind.Utc);
        var otra = Guid.NewGuid();
        var filas = new List<AsignacionSinContratoVisibleTecDto>
        {
            new(primero, ana, "Ana Pérez", !cambia, fecha),
            new(primero, otra, "Ana Pérez", !cambia, fecha.AddSeconds(5)),
            new(segundo, Guid.NewGuid(), "Pau Rius", true, fecha.AddDays(1)),
        };
        var mediador = new MediadorPorFuncion(p =>
        {
            if (p is ObtenerQuienLeeQuery) return panorama;
            if (p is ObtenerAsignacionesSinContratoVisibleTecQuery) return puedeRetirar ? filas : new List<AsignacionSinContratoVisibleTecDto>();
            var retirada = p.Should().BeOfType<RetirarTrabajadorContratoAccesoCommand>().Which;
            filas.RemoveAll(a => a.AsignacionId == retirada.AsignacionId);
            return Result.Exito();
        });
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();
        Services.AddScoped<IAsignacionesContratoTenantTec, AsignacionesContratoTenantTecConBackend>();
        var cut = Render<QuienLeeMisDocumentos>();
        cut.WaitForAssertion(() => cut.Find(".ql-autorizacion").Should().NotBeNull());
        if (!puedeRetirar)
        {
            cut.FindAll("[data-asignacion]").Should().BeEmpty();
            cut.Markup.Should().NotContain("Retirar asignación");
            return;
        }

        var bloque = cut.Find("section[aria-labelledby=ql-asignaciones-titulo]");
        bloque.TextContent.Should().Contain("un contrato vuelve a estar disponible y la lectura está autorizada")
            .And.NotContain("Nombre de otro contrato");
        var grupos = bloque.QuerySelectorAll("table");
        grupos.Should().HaveCount(2);
        grupos[0].TextContent.Should().Contain("Lectura revocada").And.Contain("Ana Pérez");
        grupos[1].TextContent.Should().Contain("Pau Rius").And.NotContain("Lectura revocada");
        foreach (var (id, hora) in new[] { (ana, "02/07/2026 · 01:15:10"), (otra, "02/07/2026 · 01:15:15") })
        {
            var fila = cut.Find($"tr[data-asignacion='{id}']");
            fila.TextContent.Should().Contain(hora);
            fila.QuerySelector("button")!.GetAttribute("aria-label").Should().Contain("Ana Pérez").And.Contain(hora);
        }
        cut.Find($"tr[data-asignacion='{ana}'] button").Click();
        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("Ana Pérez")
            .And.Contain("el contrato vuelva a estar disponible y la lectura esté autorizada")
            .And.Contain("02/07/2026 · 01:15:10").And.NotContain("01:15:15").And.NotContain("Nombre de otro contrato"));
        cut.FindAll("[role=dialog] dt").Should().HaveCount(2);
        mediador.Enviadas.OfType<RetirarTrabajadorContratoAccesoCommand>().Should().BeEmpty();
        void Confirmar() => cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Retirar asignación").Click();
        if (cambia)
        {
            filas[0] = filas[0] with { Confirmada = true };
            Confirmar();
            cut.WaitForAssertion(() => cut.Find("[data-retirar-cambio]").TextContent.Should().Contain("confirma otra vez"));
            mediador.Enviadas.OfType<RetirarTrabajadorContratoAccesoCommand>().Should().BeEmpty();
        }
        Confirmar();
        cut.WaitForAssertion(() =>
        {
            cut.FindAll("[data-asignacion]").Should().HaveCount(2);
            cut.FindAll($"tr[data-asignacion='{ana}']").Should().BeEmpty();
            cut.Find("[role=status]").TextContent.Should().Contain("Has retirado a Ana Pérez de este contrato.")
                .And.Contain("ya no lee sus documentos por él").And.NotContain("Nombre de otro contrato");
        });
        mediador.Enviadas.OfType<RetirarTrabajadorContratoAccesoCommand>().Should().Equal(
            new RetirarTrabajadorContratoAccesoCommand(ana, EstadoAsignacionTrabajadorContrato.Confirmada));
    }

    private readonly AsignacionSinContratoVisibleTecDto _fila = new(Guid.NewGuid(), Guid.NewGuid(), "Ana Pérez", false,
        new DateTime(2026, 1, 15, 9, 0, 0, DateTimeKind.Utc));

    private (IRenderedComponent<QuienLeeMisDocumentos> Pantalla, MediadorPorFuncion Mediador) AbrirRetirada(
        Func<int, IReadOnlyList<AsignacionSinContratoVisibleTecDto>> leer, Func<object> retirar)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        var panorama = new QuienLeeDto(null,
        [
            new TenantTceQuienLeeDto(_fila.TenantTceId, null, null, EstadoConfirmacionPar.Confirmado,
                0, null, [], EstadoLecturaTenantTce.SinContratoEnVigor),
        ], true);
        var lecturas = 0;
        var mediador = new MediadorPorFuncion(p => p switch
        {
            ObtenerQuienLeeQuery => panorama,
            ObtenerAsignacionesSinContratoVisibleTecQuery => leer(++lecturas),
            RetirarTrabajadorContratoAccesoCommand => retirar(),
            _ => throw new InvalidOperationException(),
        });
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();
        Services.AddScoped<IAsignacionesContratoTenantTec, AsignacionesContratoTenantTecConBackend>();
        var cut = Render<QuienLeeMisDocumentos>();
        cut.WaitForAssertion(() => cut.Find("[data-asignacion]").TextContent.Should().Contain("15/01/2026 · 10:00"));
        cut.Find("[data-asignacion] button").Click();
        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("Ana Pérez"));
        return (cut, mediador);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_segundo_clic_no_duplica_la_retirada_y_el_exito_sobrevive_a_la_recarga(bool fallaRecarga)
    {
        var pendiente = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (cut, mediador) = AbrirRetirada(_ => !pendiente.Task.IsCompleted ? [_fila]
            : fallaRecarga ? throw new InvalidOperationException() : [], () => pendiente.Task);
        var confirmacion = cut.FindComponent<RetirarAsignacionDialogo>().Instance.OnConfirmar;
        var confirmar = cut.Find("[role=dialog] .boton-destructivo");
        confirmar.Click();
        confirmar.Click();
        cut.WaitForAssertion(() => cut.Find("[role=dialog] [role=status]").TextContent.Should().Contain("Retirando"));
        // También puede llegar una confirmación que ya estaba en cola al deshabilitar el botón.
        var enCola = cut.InvokeAsync(() => confirmacion.InvokeAsync());
        pendiente.SetResult(Result.Exito());
        await enCola;

        cut.WaitForAssertion(() =>
        {
            cut.FindAll("[role=dialog], #ql-asignaciones-titulo").Should().BeEmpty();
            cut.Find("[role=status]").TextContent.Should().Be("Has retirado a Ana Pérez de este contrato.");
            if (fallaRecarga)
                cut.Markup.Should().Contain("No se han podido cargar los datos");
            else
                cut.Find(".ql-autorizacion").Should().NotBeNull();
        });
        mediador.Enviadas.OfType<RetirarTrabajadorContratoAccesoCommand>().Should()
            .Equal(new RetirarTrabajadorContratoAccesoCommand(_fila.AsignacionId, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar));
    }

    [Theory]
    [InlineData(true, "Esta asignación ya estaba retirada. No se ha cambiado nada.")]
    [InlineData(false, "La asignación ya no está disponible en esta lista. No se ha enviado la retirada.")]
    public void Distingue_YaRetirada_de_la_fila_que_desaparece_antes_de_confirmar(bool llegaAlComando, string aviso)
    {
        var (cut, mediador) = AbrirRetirada(n => n == 1 || (n == 2 && llegaAlComando) ? [_fila] : [],
            () => Result.Fallo(DecisionesTenantTecErrores.YaRetirada));
        cut.Find("[role=dialog] .boton-destructivo").Click();

        cut.WaitForAssertion(() =>
        {
            cut.FindAll("[role=dialog], [data-asignacion]").Should().BeEmpty();
            cut.Find("[role=alert]").TextContent.Should().Be(aviso);
            cut.Markup.Should().NotContain("Has retirado");
        });
        mediador.Enviadas.OfType<RetirarTrabajadorContratoAccesoCommand>().Should().HaveCount(llegaAlComando ? 1 : 0);
    }

    [Fact]
    public void Una_decision_concurrente_sin_contrato_visible_exige_revisar_la_asignacion()
    {
        var (cut, mediador) = AbrirRetirada(n => n < 3 ? [_fila] : [_fila with { Confirmada = true }],
            () => Result.Fallo(RetirarTrabajadorContratoAccesoCommand.EstadoCambiado));

        cut.Find("[role=dialog] .boton-destructivo").Click();

        cut.WaitForAssertion(() => cut.Find("[role=alert]").TextContent.Should()
            .Be("Esta asignación ha cambiado. No se ha retirado nada. Revisa la lista actualizada."));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        mediador.Enviadas.OfType<RetirarTrabajadorContratoAccesoCommand>().Should().Equal(
            new RetirarTrabajadorContratoAccesoCommand(_fila.AsignacionId, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar));
        mediador.Enviadas.OfType<ObtenerAsignacionesSinContratoVisibleTecQuery>().Should().HaveCount(3);
    }

    [Fact]
    public void Si_falla_la_relectura_no_envia_y_permite_confirmar_de_nuevo()
    {
        var (cut, mediador) = AbrirRetirada(n => n switch
        {
            2 => throw new InvalidOperationException(),
            4 => [],
            _ => [_fila],
        }, () => Result.Exito());
        cut.Find("[role=dialog] .boton-destructivo").Click();

        cut.WaitForAssertion(() => cut.Find("[data-retirar-cambio]").TextContent.Should()
            .Contain("No hemos podido comprobar el estado actual de la asignación.").And.Contain("No se ha enviado la retirada"));
        mediador.Enviadas.OfType<RetirarTrabajadorContratoAccesoCommand>().Should().BeEmpty();
        cut.Find("[role=dialog] .boton-destructivo").Click();
        cut.WaitForAssertion(() => cut.Find("[role=status]").TextContent.Should().Contain("Has retirado a Ana Pérez"));
        mediador.Enviadas.OfType<RetirarTrabajadorContratoAccesoCommand>().Should().ContainSingle();
    }

    [Fact]
    public void Si_falla_el_comando_avisa_del_resultado_incierto_y_recarga_sin_reenviar()
    {
        var (cut, mediador) = AbrirRetirada(_ => [_fila], () => throw new InvalidOperationException());
        cut.Find("[role=dialog] .boton-destructivo").Click();

        cut.WaitForAssertion(() =>
        {
            cut.FindAll("[role=dialog]").Should().BeEmpty();
            cut.Find("[role=alert]").TextContent.Should().Contain("No hemos podido confirmar si se ha retirado la asignación.")
                .And.Contain("Comprueba en la tabla si sigue asignada");
            cut.FindAll("[data-asignacion]").Should().ContainSingle();
        });
        mediador.Enviadas.OfType<ObtenerAsignacionesSinContratoVisibleTecQuery>().Should().HaveCount(3);
        mediador.Enviadas.OfType<RetirarTrabajadorContratoAccesoCommand>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Revocar_y_restablecer_dependen_de_la_cuenta_propia_desde_la_primera_consulta(bool cuentaPropia)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        var fecha = new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc);
        var panorama = new QuienLeeDto(new ConsentimientoVigenteDto(Guid.NewGuid(), fecha.AddDays(-1), "v1", null),
        [
            new TenantTceQuienLeeDto(Guid.NewGuid(), "Planta Norte", null, EstadoConfirmacionPar.Confirmado,
                0, null, [], EstadoLecturaTenantTce.Lee),
            new TenantTceQuienLeeDto(Guid.NewGuid(), "Almacenes Sur", fecha, EstadoConfirmacionPar.Confirmado,
                0, null, [], EstadoLecturaTenantTce.RevocadaPorTi, Guid.NewGuid()),
        ], cuentaPropia);
        var mediador = SinAsignaciones(_ => panorama);
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();

        var cut = Render<QuienLeeMisDocumentos>();

        cut.FindAll("tbody tr[data-cliente]").Should().HaveCount(2);
        var acciones = cut.FindAll("tbody .req-accion button");
        if (cuentaPropia)
            acciones.Select(b => b.TextContent.Trim()).Should().Equal("Revocar", "Autorizar");
        else
        {
            acciones.Should().BeEmpty();
            cut.FindAll("button.req-nombre").Should().BeEmpty("el historial exige cuenta propia");
        }
        mediador.Enviadas.OfType<ObtenerQuienLeeQuery>().Should().ContainSingle();
        mediador.Enviadas.OfType<ObtenerAsignacionesSinContratoVisibleTecQuery>().Should().HaveCount(cuentaPropia ? 1 : 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void El_boton_de_autorizar_la_lectura_exige_la_cuenta_propia_desde_la_primera_consulta(bool cuentaPropia)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        var panorama = new QuienLeeDto(null, [], cuentaPropia, new EmpresaAutorizanteTec("Empresa propia", "B10380186"));
        var mediador = new MediadorPorFuncion(_ => panorama);
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();

        var cut = Render<QuienLeeMisDocumentos>();

        cut.FindAll(".ql-autorizacion button").Select(b => b.TextContent.Trim()).Should().Equal(cuentaPropia ? new[] { "Autorizar" } : Array.Empty<string>());
    }

    [Fact]
    public void Autorizar_envia_el_Tenant_TCE_elegido_con_la_revocacion_que_se_ve_y_relee_tras_denegacion()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        var otro = Guid.NewGuid();
        var elegido = Guid.NewGuid();
        var revocacionOtro = Guid.NewGuid();
        var revocacionElegido = Guid.NewGuid();
        var revocadaEl = new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc);
        var denegada = false;

        QuienLeeDto Panorama() => new(
            new ConsentimientoVigenteDto(Guid.NewGuid(), revocadaEl.AddDays(-1), "v1", "Javier Lacasa"),
            [
                new TenantTceQuienLeeDto(otro, "Planta Norte", revocadaEl, EstadoConfirmacionPar.Confirmado,
                    0, null, [], EstadoLecturaTenantTce.RevocadaPorTi, revocacionOtro),
                new TenantTceQuienLeeDto(elegido, denegada ? "Almacenes Sur S.A." : "Almacenes Sur", revocadaEl,
                    EstadoConfirmacionPar.Confirmado, 0, null, [], EstadoLecturaTenantTce.RevocadaPorTi, revocacionElegido),
            ], TieneCuentaPropiaAdministradora: true);

        var mediador = SinAsignaciones(peticion =>
        {
            if (peticion is ObtenerQuienLeeQuery)
                return Panorama();

            denegada = true;
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministrador);
        });
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();

        var cut = Render<QuienLeeMisDocumentos>();
        cut.FindAll("tbody .req-accion button").Count(b => b.TextContent.Trim() == "Autorizar").Should().Be(2);
        cut.FindAll("tbody tr").Single(f => f.TextContent.Contains("Almacenes Sur"))
            .QuerySelector(".req-accion button")!.Click();
        cut.Find("[role=dialog] .boton-primario, [role=alertdialog] .boton-primario").Click();

        mediador.Enviadas.Should().SatisfyRespectively(
            p => p.Should().BeOfType<ObtenerQuienLeeQuery>(),
            p => p.Should().BeOfType<ObtenerAsignacionesSinContratoVisibleTecQuery>(),
            p => p.Should().Be(new RestablecerLecturaTenantTceCommand(elegido, revocacionElegido)),
            p => p.Should().BeOfType<ObtenerQuienLeeQuery>(),
            p => p.Should().BeOfType<ObtenerAsignacionesSinContratoVisibleTecQuery>());
        cut.FindAll("[role=alert]").Should().Contain(a => a.TextContent.Contains("Solo el Administrador de tu organización"));
        var fila = cut.Find($"tr[data-cliente='{elegido}']");
        fila.TextContent.Should().Contain("Almacenes Sur S.A.");
        fila.QuerySelector(".req-accion button")!.TextContent.Trim().Should().Be("Autorizar");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sin_nombre_las_fechas_y_el_ordinal_identifican_la_misma_fila_al_confirmar_y_al_releer(bool restablecer)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        var primero = Guid.Parse("10000000-0000-0000-0000-000000000001");
        var segundo = Guid.Parse("20000000-0000-0000-0000-000000000002");
        var fecha = new DateTime(2026, 11, 1, 23, 30, 0, DateTimeKind.Utc);
        var consentimiento = new ConsentimientoVigenteDto(Guid.NewGuid(), fecha, "v1", null);
        var fila = new TenantTceQuienLeeDto(segundo, null, restablecer ? fecha.AddDays(4) : null,
            EstadoConfirmacionPar.Confirmado, 0, null, [],
            restablecer ? EstadoLecturaTenantTce.RevocadaPorTi : EstadoLecturaTenantTce.SinContratoEnVigor,
            restablecer ? Guid.NewGuid() : null, fecha.AddDays(1));
        var otra = fila with { TenantTceId = primero, RevocacionId = restablecer ? Guid.NewGuid() : null };
        var distinta = fila with
        {
            TenantTceId = Guid.NewGuid(),
            ConfirmadaEnUtc = restablecer ? fila.ConfirmadaEnUtc : fecha.AddDays(2),
            RevocadaEnUtc = restablecer ? fecha.AddDays(5) : null,
            RevocacionId = restablecer ? Guid.NewGuid() : null,
        };
        var lecturas = 0;
        var mediador = SinAsignaciones(peticion =>
        {
            if (peticion is ObtenerQuienLeeQuery)
                return new QuienLeeDto(consentimiento, ++lecturas == 1 ? [fila, otra, distinta] : [distinta, otra, fila], true);
            return Result.Fallo(ConsentimientoLecturaErrores.DecisionCambiada);
        });
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();
        var cut = Render<QuienLeeMisDocumentos>();
        string Rotulo(Guid id) => cut.Find($"tr[data-cliente='{id}'] .req-nombre").TextContent.Trim();

        var rotulo = Rotulo(segundo);
        rotulo.Should().Contain("Autorización única del 02/11/2026").And.Contain("Confirmado el 03/11/2026 · 00:30")
            .And.EndWith("n.º 2").And.NotContain(segundo.ToString());
        Rotulo(primero).Should().EndWith("n.º 1");
        Rotulo(distinta.TenantTceId).Should().EndWith(restablecer ? "07/11/2026" : "04/11/2026").And.NotContain("n.º");
        if (restablecer)
            rotulo.Should().Contain("Revocado el 06/11/2026 · 00:30");
        else
            rotulo.Should().NotContain("Revocado");

        cut.Find($"tr[data-cliente='{segundo}'] .req-accion button").Click();
        mediador.Enviadas.Should().SatisfyRespectively(
            p => p.Should().BeOfType<ObtenerQuienLeeQuery>(),
            p => p.Should().BeOfType<ObtenerAsignacionesSinContratoVisibleTecQuery>());
        cut.Find("[role=dialog], [role=alertdialog]").TextContent.Should().Contain(rotulo);
        cut.Find(restablecer ? "[role=dialog] .boton-primario" : "[role=dialog] .boton-destructivo").Click();

        if (restablecer)
            mediador.Enviadas.Should().ContainSingle(p => p.Equals(new RestablecerLecturaTenantTceCommand(segundo, fila.RevocacionId!.Value)));
        else
            mediador.Enviadas.Should().ContainSingle(p => p.Equals(new RevocarLecturaTenantTceCommand(segundo)));
        lecturas.Should().Be(2);
        Rotulo(segundo).Should().Be(rotulo);
        cut.Find("[role=alert]").TextContent.Should().Contain("La decisión de lectura ha cambiado");
        cut.Find(".ql-autorizacion button").Click();
        cut.FindAll("[role=alert]").Should().BeEmpty();
    }

    [Fact]
    public void Al_revocar_dos_de_tres_lecturas_sin_nombre_las_horas_siguen_identificando_a_cada_Tenant_TCE()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        var inicio = new DateTime(2026, 7, 1, 22, 30, 0, DateTimeKind.Utc);
        var consentimiento = new ConsentimientoVigenteDto(Guid.NewGuid(), inicio.AddDays(-1), "v1", null);
        var filas = Enumerable.Range(0, 3).Select(i => new TenantTceQuienLeeDto(
            Guid.NewGuid(), null, null, EstadoConfirmacionPar.Confirmado, 0, null, [],
            EstadoLecturaTenantTce.Lee, ConfirmadaEnUtc: inicio.AddHours(i))).ToArray();
        var mediador = SinAsignaciones(peticion =>
        {
            if (peticion is ObtenerQuienLeeQuery)
                return new QuienLeeDto(consentimiento, filas, true);
            if (peticion is RevocarLecturaTenantTceCommand revocar)
            {
                var i = Array.FindIndex(filas, f => f.TenantTceId == revocar.TenantTceId);
                filas[i] = filas[i] with
                {
                    Estado = EstadoLecturaTenantTce.RevocadaPorTi,
                    RevocadaEnUtc = inicio.AddHours(8).AddSeconds(i),
                    RevocacionId = Guid.NewGuid(),
                };
            }
            return Result.Exito();
        });
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();
        var cut = Render<QuienLeeMisDocumentos>();
        string Selector(int i) => $"tr[data-cliente='{filas[i].TenantTceId}']";
        string Rotulo(int i) => cut.Find($"{Selector(i)} .req-nombre").TextContent.Trim();
        var iniciales = Enumerable.Range(0, 3).Select(Rotulo).ToArray();
        for (var i = 0; i < filas.Length; i++)
            iniciales[i].Should().Be($"Cliente sin nombre disponible · Autorización única del 01/07/2026 · Confirmado el 02/07/2026 · 0{i}:30");

        foreach (var i in new[] { 1, 2 })
        {
            cut.Find($"{Selector(i)} .req-accion button").Click();
            cut.Find("[role=dialog]").TextContent.Should().Contain(iniciales[i]);
            cut.Find("[role=dialog] .boton-destructivo").Click();
        }

        Rotulo(0).Should().Be(iniciales[0]);
        Rotulo(1).Should().Be($"{iniciales[1]} · Revocado el 02/07/2026 · 08:30:01");
        Rotulo(2).Should().Be($"{iniciales[2]} · Revocado el 02/07/2026 · 08:30:02");
        cut.Find($"{Selector(1)} .req-accion button").Click();
        cut.Find("[role=dialog]").TextContent.Should().Contain(Rotulo(1));
        cut.Find("[role=dialog] .boton-primario").Click();
        mediador.Enviadas.OfType<RestablecerLecturaTenantTceCommand>().Should()
            .Equal(new RestablecerLecturaTenantTceCommand(filas[1].TenantTceId, filas[1].RevocacionId!.Value));
    }

    [Fact]
    public void Sin_consentimiento_relee_y_el_error_no_se_arrastra_al_dialogo_de_otra_fila()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        var consentimiento = new ConsentimientoVigenteDto(Guid.NewGuid(), DateTime.UtcNow, "v1", null);
        var fila = new TenantTceQuienLeeDto(Guid.NewGuid(), null, null, EstadoConfirmacionPar.SinDecidir,
            0, null, [], EstadoLecturaTenantTce.SinConfirmar);
        var lecturas = 0;
        var mediador = SinAsignaciones(peticion => peticion is ObtenerQuienLeeQuery
            ? new QuienLeeDto(++lecturas == 1 ? consentimiento : null, [fila], true)
            : Result.Fallo(ConsentimientoLecturaErrores.SinConsentimiento));
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();
        var cut = Render<QuienLeeMisDocumentos>();

        cut.Find(".ql-autorizacion button").Click();
        cut.Find(".boton-destructivo").Click();
        mediador.Enviadas.Should().ContainSingle(p => p.Equals(new RevocarConsentimientoLecturaCommand(consentimiento.ConsentimientoId)));
        lecturas.Should().Be(2);
        cut.Find("[role=alert]").TextContent.Should().Contain("Ya no hay una autorización única");
        cut.Find("tbody .req-nombre").TextContent.Trim().Should().Be("Cliente sin nombre disponible");
        cut.Find("tbody .req-accion button").Click();
        cut.Find("[role=dialog], [role=alertdialog]").TextContent.Should().Contain("Revocar la lectura");
        cut.FindAll("[role=alert]").Should().BeEmpty();
    }

    [Fact]
    public void Revocar_denegado_con_la_recarga_caida_cierra_el_dialogo_y_no_deja_reintentar()
    {
        // Codex 6.3 sobre 5f5469029 (P2): si el Command deniega y la recarga falla, el panorama anterior (cuenta propia) y
        // el diálogo abierto no pueden sobrevivir; se dice el motivo de la denegación y no queda ningún «Revocar» activo.
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        var clienteEmpresarialId = Guid.NewGuid();
        var lecturas = 0;
        var mediador = SinAsignaciones(peticion =>
        {
            if (peticion is ObtenerQuienLeeQuery)
            {
                if (++lecturas > 1)
                    throw new InvalidOperationException("La recarga del panorama falla.");
                return new QuienLeeDto(
                    new ConsentimientoVigenteDto(Guid.NewGuid(), new DateTime(2026, 11, 9, 8, 0, 0, DateTimeKind.Utc), "v1", null),
                    [
                        new TenantTceQuienLeeDto(clienteEmpresarialId, "Planta Norte", null, EstadoConfirmacionPar.Confirmado,
                            0, null, [], EstadoLecturaTenantTce.Lee),
                    ], TieneCuentaPropiaAdministradora: true);
            }

            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministrador);
        });
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecConBackend>();

        var cut = Render<QuienLeeMisDocumentos>();
        cut.FindAll("tbody .req-accion button").Single(b => b.TextContent.Trim() == "Revocar").Click();
        cut.Find("[role=dialog] .boton-destructivo, [role=alertdialog] .boton-destructivo").Click();

        mediador.Enviadas.Should().SatisfyRespectively(
            p => p.Should().BeOfType<ObtenerQuienLeeQuery>(),
            p => p.Should().BeOfType<ObtenerAsignacionesSinContratoVisibleTecQuery>(),
            p => p.Should().Be(new RevocarLecturaTenantTceCommand(clienteEmpresarialId)),
            p => p.Should().BeOfType<ObtenerQuienLeeQuery>());
        cut.FindAll("[role=dialog], [role=alertdialog]").Should().BeEmpty();
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Revocar");
        // Tampoco queda el panorama anterior: el contador de la cabecera no sigue contando sus filas.
        cut.FindAll(".cabecera-listado-contador").Should().BeEmpty();
        cut.FindAll("[role=alert]").Should().ContainSingle()
            .Which.TextContent.Should().Contain("Solo el Administrador de tu organización");
    }
}
