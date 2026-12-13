using Bunit;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public sealed class RestablecerLecturaTenantTcePantallaTests : BunitContext
{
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
        var mediador = new MediadorPorFuncion(_ => panorama);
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
            cut.Find("button.req-nombre").Click();
            cut.FindAll("[data-registro-no-disponible]").Should().ContainSingle();
        }
        mediador.Enviadas.Should().ContainSingle().Which.Should().BeOfType<ObtenerQuienLeeQuery>();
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

        var mediador = new MediadorPorFuncion(peticion =>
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

        mediador.Enviadas.Should().SatisfyRespectively(
            p => p.Should().BeOfType<ObtenerQuienLeeQuery>(),
            p => p.Should().Be(new RestablecerLecturaTenantTceCommand(elegido, revocacionElegido)),
            p => p.Should().BeOfType<ObtenerQuienLeeQuery>());
        cut.FindAll("[role=alert]").Should().Contain(a => a.TextContent.Contains("Solo el Administrador de tu organización"));
        var fila = cut.Find($"tr[data-cliente='{elegido}']");
        fila.TextContent.Should().Contain("Almacenes Sur S.A.");
        fila.QuerySelector(".req-accion button")!.TextContent.Trim().Should().Be("Autorizar");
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
        var mediador = new MediadorPorFuncion(peticion =>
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
