using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.DerechosInteresado.Commands.RegistrarSolicitudDerechoInteresado;
using CaeManager.Application.DerechosInteresado.Commands.TramitarSolicitudDerechoInteresado;
using CaeManager.Application.DerechosInteresado.Queries;
using CaeManager.Domain.Common;
using CaeManager.Domain.DerechosInteresado;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Cumplimiento;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

public class SolicitudesDerechosTests : BunitContext
{
    private readonly Registro _registro = new();

    public SolicitudesDerechosTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => _registro);
    }

    private static SolicitudDerechoInteresadoDto Recibida()
    {
        var hoy = DiaDeNegocio.Hoy();
        var solicitud = SolicitudDerechoInteresado.Registrar(TipoDerechoInteresado.Acceso,
            CanalEntradaSolicitudDerecho.Presencial, hoy, "Ana", null, "Copia", Guid.NewGuid(),
            hoy, DiaDeNegocio.InicioEnUtc(hoy));
        return SolicitudDerechoInteresadoDto.Desde(solicitud);
    }

    [Fact]
    public async Task Se_puede_registrar_sin_ver_solicitudes_ni_consultar_la_ficha()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var cut = Render<SolicitudesDerechos>();
        cut.FindAll(".solicitudes-derechos").Should().BeEmpty();
        cut.FindAll(".registro-derecho select")[0].Change("Acceso");
        cut.FindAll(".registro-derecho select")[1].Change("Telefono");
        await cut.FindComponent<CampoTexto>().Find("input").InputAsync(new ChangeEventArgs { Value = "  Ana  " });
        cut.Find(".registro-derecho textarea").Input("Copia");
        await cut.FindAll(".registro-derecho button").Single(b => b.TextContent.Contains("Registrar solicitud"))
            .ClickAsync(new MouseEventArgs());

        _registro.Enviados.OfType<RegistrarSolicitudDerechoInteresadoCommand>().Should().Equal(
            new RegistrarSolicitudDerechoInteresadoCommand(TipoDerechoInteresado.Acceso,
                CanalEntradaSolicitudDerecho.Telefono, DiaDeNegocio.Hoy(), "Ana", null, "Copia"));
        _registro.Enviados.OfType<ObtenerSolicitudDerechoInteresadoQuery>().Should().BeEmpty();
        cut.Find(".registro-derecho [role=status]").TextContent.Should().Contain("registrada");
    }

    [Fact]
    public async Task Cambiar_de_pagina_vuelve_a_consultar_la_lista_sin_abrir_fichas()
    {
        _registro.Fila = Recibida();
        _registro.Total = PaginaSolicitudesDerecho.Tamano + 1;
        var cut = Render<SolicitudesDerechos>();
        var paginador = cut.FindComponent<PaginadorSimple>();
        await cut.InvokeAsync(() => paginador.Instance.PaginaActualChanged.InvokeAsync(2));

        _registro.Enviados.OfType<ListarSolicitudesDerechoInteresadoQuery>().Select(q => q.Pagina).Should().Equal(1, 2);
        _registro.Enviados.OfType<ObtenerSolicitudDerechoInteresadoQuery>().Should().BeEmpty();
        cut.FindComponent<PaginadorSimple>().Instance.PaginaActual.Should().Be(2);
    }

    [Fact]
    public async Task Si_se_pierde_la_respuesta_del_alta_no_se_reenvia_el_formulario_ni_se_abre_la_ficha()
    {
        _registro.PerderPrimeraRespuesta = true;
        var cut = Render<SolicitudesDerechos>();
        async Task RellenarAsync()
        {
            cut.FindAll(".registro-derecho select")[0].Change("Acceso");
            cut.FindAll(".registro-derecho select")[1].Change("Telefono");
            await cut.FindComponent<CampoTexto>().Find("input").InputAsync(new ChangeEventArgs { Value = "Ana" });
        }
        await RellenarAsync();
        await cut.FindAll(".registro-derecho button").Single(b => b.TextContent.Contains("Registrar solicitud")).ClickAsync(new MouseEventArgs());

        cut.Find(".registro-derecho [role=alert]").TextContent.Should().Contain("quien tramita");
        cut.FindAll(".registro-derecho select").Should().BeEmpty();
        cut.Find(".registro-derecho button").Click();
        cut.FindAll(".registro-derecho button").Single(b => b.TextContent.Contains("Registrar solicitud")).HasAttribute("disabled").Should().BeTrue();
        _registro.Enviados.OfType<RegistrarSolicitudDerechoInteresadoCommand>().Should().ContainSingle();
        _registro.Enviados.OfType<ObtenerSolicitudDerechoInteresadoQuery>().Should().BeEmpty();

        _registro.Guardadas.Select(s => s.PlazoVencimiento).Should().ContainSingle();
        await RellenarAsync();
        await cut.FindAll(".registro-derecho button").Single(b => b.TextContent.Contains("Registrar solicitud")).ClickAsync(new MouseEventArgs());
        _registro.Enviados.OfType<RegistrarSolicitudDerechoInteresadoCommand>().Should().HaveCount(2);
        _registro.Guardadas.Select(s => s.Id).Distinct().Should().HaveCount(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_alta_tardia_respeta_la_apertura_y_el_borrador_de_otra_solicitud(bool aperturaEnCurso)
    {
        var fila = Recibida();
        _registro.Fila = fila;
        var alta = new TaskCompletionSource<Result<Guid>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lectura = new TaskCompletionSource<SolicitudDerechoInteresadoDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _registro.AltaPendiente = alta.Task;
        if (aperturaEnCurso) _registro.FichaPendiente = lectura.Task;
        var cut = Render<SolicitudesDerechos>();
        cut.FindAll(".registro-derecho select")[0].Change("Acceso");
        cut.FindAll(".registro-derecho select")[1].Change("Telefono");
        await cut.FindComponent<CampoTexto>().Find("input").InputAsync(new ChangeEventArgs { Value = "Beatriz" });
        var registrar = cut.FindAll(".registro-derecho button").Single(b => b.TextContent.Contains("Registrar solicitud"))
            .ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => _registro.Enviados.OfType<RegistrarSolicitudDerechoInteresadoCommand>().Should().ContainSingle());
        var abrir = cut.Find(".solicitudes-derechos button").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => _registro.Enviados.OfType<ObtenerSolicitudDerechoInteresadoQuery>().Should().ContainSingle());

        if (!aperturaEnCurso)
        {
            await abrir;
            cut.FindAll(".ficha-derecho button").Single(b => b.TextContent.Contains("Denegar")).Click();
            cut.Find(".ficha-derecho textarea").Input("Falta acreditar la identidad");
        }

        alta.SetResult(Result.Exito(Guid.NewGuid()));
        await registrar;
        lectura.SetResult(fila);
        await abrir;
        _registro.Enviados.OfType<ListarSolicitudesDerechoInteresadoQuery>().Should().ContainSingle();
        cut.Find(".ficha-derecho").TextContent.Should().Contain(fila.NombreInteresado);
        if (aperturaEnCurso)
            cut.FindAll(".ficha-derecho button").First().Click();
        else
        {
            cut.FindAll(".ficha-derecho button").Last().Click();
            _registro.Enviados.OfType<DenegarSolicitudDerechoCommand>().Should().Equal(
                new DenegarSolicitudDerechoCommand(fila.Id, "Falta acreditar la identidad", fila.Version));
        }
        _registro.Enviados.OfType<ListarSolicitudesDerechoInteresadoQuery>().Should().HaveCount(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Verificar_exige_confirmar_la_misma_version_y_nunca_resuelve_una_recibida(bool cambia)
    {
        var fila = Recibida();
        _registro.Fila = fila;
        var cut = Render<SolicitudesDerechos>();
        cut.Find(".solicitudes-derechos button").Click();
        cut.Find(".ficha-derecho").TextContent.Should().NotContain("Resolver solicitud");
        cut.FindAll(".ficha-derecho button").Single(b => b.TextContent.Contains("verificada")).Click();
        _registro.Enviados.OfType<ICommand>().Should().BeEmpty();
        if (cambia) _registro.Fila = fila with { Version = Guid.NewGuid() };
        cut.FindAll(".ficha-derecho button").Single(b => b.TextContent.Contains("Confirmar")).Click();
        if (cambia)
        {
            _registro.Enviados.OfType<ICommand>().Should().BeEmpty();
            cut.Find(".ficha-derecho [role=alert]").TextContent.Should().Contain("ha cambiado");
            cut.FindAll(".ficha-derecho h3").Should().BeEmpty();
        }
        else
        {
            _registro.Enviados.OfType<VerificarIdentidadSolicitudDerechoCommand>().Should().Equal(
                new VerificarIdentidadSolicitudDerechoCommand(fila.Id, fila.Version));
            _registro.Enviados.OfType<ListarSolicitudesDerechoInteresadoQuery>().Should().HaveCount(2);
        }
    }

    [Fact]
    public void Si_el_comando_detecta_un_cambio_tras_la_relectura_se_retira_la_ficha()
    {
        var fila = Recibida();
        _registro.Fila = fila;
        _registro.ResultadoPaso = Result.Fallo(ConcurrenciaOptimista.Conflicto("esta solicitud"));
        var cut = Render<SolicitudesDerechos>();
        cut.Find(".solicitudes-derechos button").Click();
        cut.FindAll(".ficha-derecho button").Single(b => b.TextContent.Contains("verificada")).Click();
        cut.FindAll(".ficha-derecho button").Single(b => b.TextContent.Contains("Confirmar")).Click();

        _registro.Enviados.OfType<ObtenerSolicitudDerechoInteresadoQuery>().Should().HaveCount(2);
        _registro.Enviados.OfType<ICommand>().Should().Equal(new VerificarIdentidadSolicitudDerechoCommand(fila.Id, fila.Version));
        cut.Find(".ficha-derecho [role=alert]").TextContent.Should().Contain("ha cambiado");
        cut.Find(".ficha-derecho").TextContent.Should().NotContain(fila.NombreInteresado);
        cut.FindAll(".ficha-derecho button").Should().ContainSingle();
    }

    [Theory]
    [InlineData(null, "No consta")]
    [InlineData("  ", "No consta")]
    [InlineData("Petición compleja", "Petición compleja")]
    public void La_prorroga_muestra_el_plazo_original_y_el_motivo_disponible(string? motivo, string esperado)
    {
        var fila = Recibida();
        _registro.Fila = fila with
        {
            EstaProrrogada = true,
            PlazoVencimiento = fila.PlazoOrdinario.AddDays(10),
            MotivoProrroga = motivo
        };
        var cut = Render<SolicitudesDerechos>();
        cut.Find(".solicitudes-derechos button").Click();
        cut.Find(".ficha-derecho").TextContent.Should().Contain(
            $"Plazo original hasta el {fila.PlazoOrdinario:d}. Motivo de la prórroga — {esperado}");
    }

    [Theory]
    [InlineData(8, EstadoSolicitudDerecho.Recibida, false)]
    [InlineData(7, EstadoSolicitudDerecho.Recibida, true)]
    [InlineData(3, EstadoSolicitudDerecho.EnCurso, true)]
    [InlineData(3, EstadoSolicitudDerecho.Resuelta, false)]
    [InlineData(3, EstadoSolicitudDerecho.Denegada, false)]
    public void El_aviso_previo_solo_se_muestra_en_la_ultima_semana_de_una_solicitud_abierta(
        int dias, EstadoSolicitudDerecho estado, bool visible)
    {
        using var reloj = RelojDePrueba.FijarDia();
        _registro.Fila = Recibida() with { PlazoVencimiento = DiaDeNegocio.Hoy().AddDays(dias), Estado = estado };
        var cut = Render<SolicitudesDerechos>();
        cut.Find(".solicitudes-derechos").TextContent.Contains("Vence en los próximos 7 días").Should().Be(visible);
    }

    [Fact]
    public void Vencida_no_se_ofrece_prorroga_y_denegar_exige_motivo()
    {
        var ayer = DiaDeNegocio.Hoy().AddDays(-1);
        _registro.Fila = Recibida() with { PlazoOrdinario = ayer, PlazoVencimiento = ayer };
        var cut = Render<SolicitudesDerechos>();
        cut.Find(".solicitudes-derechos").TextContent.Should().Contain("Plazo vencido");
        cut.Find(".solicitudes-derechos button").Click();
        cut.Find(".ficha-derecho").TextContent.Should().NotContain("Prorrogar");
        cut.FindAll(".ficha-derecho button").Single(b => b.TextContent.Contains("Denegar")).Click();
        cut.FindAll(".ficha-derecho button").Last().HasAttribute("disabled").Should().BeTrue();
        cut.Find(".ficha-derecho textarea").Input("Falta acreditar la identidad");
        cut.FindAll(".ficha-derecho button").Last().Click();
        _registro.Enviados.OfType<DenegarSolicitudDerechoCommand>().Should().Equal(
            new DenegarSolicitudDerechoCommand(_registro.Fila.Id, "Falta acreditar la identidad", _registro.Fila.Version));
    }

    [Theory]
    [InlineData(EstadoSolicitudDerecho.IdentidadVerificada, "Iniciar tramitación")]
    [InlineData(EstadoSolicitudDerecho.EnCurso, "Resolver solicitud")]
    public void La_ficha_envia_el_paso_correspondiente_al_estado(EstadoSolicitudDerecho estado, string accion)
    {
        var fila = Recibida() with { Estado = estado };
        _registro.Fila = fila;
        var cut = Render<SolicitudesDerechos>();
        cut.Find(".solicitudes-derechos button").Click();
        cut.FindAll(".ficha-derecho button").Single(b => b.TextContent.Contains(accion)).Click();
        if (estado == EstadoSolicitudDerecho.EnCurso)
            cut.Find(".ficha-derecho textarea").Input("Se entrega la copia");
        cut.FindAll(".ficha-derecho button").Single(b => b.TextContent.Contains("Confirmar")).Click();
        if (estado == EstadoSolicitudDerecho.EnCurso)
            _registro.Enviados.OfType<ResolverSolicitudDerechoCommand>().Should().Equal(
                new ResolverSolicitudDerechoCommand(fila.Id, "Se entrega la copia", fila.Version));
        else
            _registro.Enviados.OfType<IniciarTramitacionSolicitudDerechoCommand>().Should().Equal(
                new IniciarTramitacionSolicitudDerechoCommand(fila.Id, fila.Version));
    }

    [Fact]
    public async Task La_prorroga_necesita_un_vencimiento_posterior_al_ordinario()
    {
        var fila = Recibida();
        _registro.Fila = fila;
        var cut = Render<SolicitudesDerechos>();
        cut.Find(".solicitudes-derechos button").Click();
        cut.FindAll(".ficha-derecho button").Single(b => b.TextContent.Contains("Prorrogar")).Click();
        cut.Find(".ficha-derecho textarea").Input("Petición compleja");
        var fecha = cut.FindComponent<TramitacionDerecho>().FindComponent<CampoFecha>();
        await cut.InvokeAsync(() => fecha.Instance.ValorChanged.InvokeAsync(fila.PlazoOrdinario));
        cut.FindAll(".ficha-derecho button").Last().HasAttribute("disabled").Should().BeTrue();
        var nuevo = fila.PlazoOrdinario.AddDays(1);
        await cut.InvokeAsync(() => fecha.Instance.ValorChanged.InvokeAsync(nuevo));
        cut.FindAll(".ficha-derecho button").Last().Click();
        _registro.Enviados.OfType<ProrrogarSolicitudDerechoCommand>().Should().Equal(
            new ProrrogarSolicitudDerechoCommand(fila.Id, nuevo, "Petición compleja", fila.Version));
    }

    private sealed class Registro : IMediator
    {
        public List<object> Enviados { get; } = [];
        public SolicitudDerechoInteresadoDto? Fila { get; set; }
        public Result ResultadoPaso { get; set; } = Result.Exito();
        public bool PerderPrimeraRespuesta { get; set; }
        public List<SolicitudDerechoInteresado> Guardadas { get; } = [];
        public int Total { get; set; } = 1;
        public Task<Result<Guid>>? AltaPendiente { get; set; }
        public Task<SolicitudDerechoInteresadoDto?>? FichaPendiente { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            if (request is RegistrarSolicitudDerechoInteresadoCommand comando)
            {
                if (AltaPendiente is { } alta)
                    return (Task<TResponse>)(object)alta;
                var hoy = DiaDeNegocio.Hoy();
                var solicitud = SolicitudDerechoInteresado.Registrar(comando.Tipo, comando.Canal, comando.FechaRecepcion,
                    comando.NombreInteresado, comando.TrabajadorId, comando.Descripcion, Guid.NewGuid(), hoy, DiaDeNegocio.InicioEnUtc(hoy));
                Guardadas.Add(solicitud);
                if (PerderPrimeraRespuesta && Guardadas.Count == 1)
                    throw new IOException();
                return Task.FromResult((TResponse)(object)Result.Exito(solicitud.Id));
            }
            if (request is ObtenerSolicitudDerechoInteresadoQuery && FichaPendiente is { } lectura)
                return (Task<TResponse>)(object)lectura;
            object? respuesta = request switch
            {
                ListarSolicitudesDerechoInteresadoQuery lista => Fila is { } fila
                    ? new PaginaSolicitudesDerecho([new FilaSolicitudDerecho(fila.Id, fila.Tipo, fila.NombreInteresado, fila.Estado,
                        fila.PlazoVencimiento)], lista.Pagina, Total)
                    : new PaginaSolicitudesDerecho([], 1, 0),
                ObtenerSolicitudDerechoInteresadoQuery ficha when Fila?.Id == ficha.SolicitudId => Fila,
                VerificarIdentidadSolicitudDerechoCommand or DenegarSolicitudDerechoCommand
                    or IniciarTramitacionSolicitudDerechoCommand or ResolverSolicitudDerechoCommand
                    or ProrrogarSolicitudDerechoCommand => ResultadoPaso,
                _ => throw new NotSupportedException()
            };
            return Task.FromResult((TResponse)respuesta!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
