using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CerrarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Tests;

public sealed partial class PanelParticipacionesContratoTests
{
    private sealed class TenantDePrueba : ITenantActual
    {
        public Guid? TenantId { get; set; } = Guid.NewGuid();
    }

    private readonly TenantDePrueba _tenant = new();
    private const string Correo = "montajes@example.org";
    private const string EstadoMensaje = "[data-pieza=estado-mensaje]";
    private const string Reintentar = "Reintentar el envío del mensaje";
    private const string Baja = "Retirar Participación";

    private async Task<IRenderedComponent<ContratoAccesoDetalle>> RedactarAsync(bool retirada = false, string? texto = "Uno <dos>\nTres")
    {
        var primera = _primera with { CorreoComunicaciones = Correo };
        _mediador.NombresPorParticipacion[_segunda.Id] = "Andamios";
        var cut = await AbrirAsync(retirada ? [primera, _segunda with { CorreoComunicaciones = "otra@example.org" }] : [primera]);
        if (retirada) await PulsarAsync(cut, Baja, $"{Panel} tbody tr:first-child");
        else await PulsarAsync(cut, "Finalizar", Cabecera);

        var redaccion = cut.Find("[data-pieza=mensaje-salida]");
        redaccion.TextContent.Should().Contain(Correo).And.NotContain("otra@example.org").And.NotContain("personal@example.org");
        redaccion.QuerySelector("textarea")!.TextContent.Should().BeEmpty();
        if (texto is not null)
            await cut.Find("[data-pieza=mensaje-salida] textarea").InputAsync(new ChangeEventArgs { Value = texto });
        return cut;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Solo_tras_confirmar_la_baja_envia_el_texto_a_la_Empresa_de_la_Participacion(bool retirada)
    {
        var cut = await RedactarAsync(retirada);
        _mediador.Enviadas.OfType<EnviarMensajeNuevoCommand>().Should().BeEmpty();
        var orden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tipo = retirada ? typeof(RetirarParticipacionContratoAccesoCommand) : typeof(CerrarContratoAccesoCommand);
        _mediador.Espera = (tipo, orden);
        var confirmar = cut.FindComponents<DialogoConfirmacion>().Single(d => d.Instance.Visible).Instance.OnConfirmar;
        var envio = PulsarAsync(cut, retirada ? Baja : "Finalizar", ".modal-pie");
        try
        {
            cut.WaitForAssertion(() => _mediador.Enviadas.Should().ContainSingle(x => x.GetType() == tipo));
            await cut.InvokeAsync(() => confirmar.InvokeAsync());
            _mediador.Enviadas.OfType<EnviarMensajeNuevoCommand>().Should().BeEmpty();
        }
        finally
        {
            orden.TrySetResult();
            await envio;
        }
        _mediador.Enviadas.Should().ContainSingle(x => x.GetType() == tipo);
        var mensaje = _mediador.Enviadas.OfType<EnviarMensajeNuevoCommand>().Should().ContainSingle().Which;
        mensaje.EmpresaId.Should().Be(_primera.EmpresaContratistaId);
        mensaje.ClienteId.Should().BeNull();
        mensaje.Destinatarios.Should().Equal(Correo);
        mensaje.CuerpoHtml.Should().Be("Uno &lt;dos&gt;<br>Tres");
        mensaje.Asunto.Should().Be("Contrato de acceso");
        mensaje.Adjuntos.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task Se_puede_finalizar_sin_mensaje(string? texto)
    {
        var cut = await RedactarAsync(texto: texto);
        await PulsarAsync(cut, "Finalizar", ".modal-pie");
        _mediador.Enviadas.OfType<CerrarContratoAccesoCommand>().Should().ContainSingle();
        _mediador.Enviadas.OfType<EnviarMensajeNuevoCommand>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("correo no válido")]
    public async Task Sin_contacto_valido_explica_la_ausencia_y_permite_cerrar(string? correo)
    {
        var cut = await AbrirAsync([_primera with { CorreoComunicaciones = correo }]);
        await PulsarAsync(cut, "Finalizar", Cabecera);
        cut.Find("[role=dialog]").TextContent.Should().Contain("No hay un contacto válido");
        cut.FindAll("[data-pieza=mensaje-salida]").Should().BeEmpty();
        await PulsarAsync(cut, "Finalizar", ".modal-pie");
        _mediador.Enviadas.OfType<CerrarContratoAccesoCommand>().Should().ContainSingle();
        _mediador.Enviadas.OfType<EnviarMensajeNuevoCommand>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(ConcurrenciaOptimista.CodigoConflicto, true)]
    [InlineData(ConcurrenciaOptimista.CodigoConflicto, false)]
    [InlineData("AutorizacionInbound.SinCapacidad", false)]
    [InlineData("AutorizacionInbound.SinCapacidad", true)]
    [InlineData("ContratoAcceso.NoEncontrado", false)]
    public async Task El_rechazo_de_la_baja_impide_el_envio(string codigo, bool retirada)
    {
        var cut = await RedactarAsync(retirada);
        _mediador.ResultadoSalida = Result.Fallo(Error.Crear(codigo, "No se guardó el cambio."));
        await PulsarAsync(cut, retirada ? Baja : "Finalizar", ".modal-pie");
        _mediador.Enviadas.Count(x => x is CerrarContratoAccesoCommand or RetirarParticipacionContratoAccesoCommand).Should().Be(1);
        _mediador.Enviadas.OfType<EnviarMensajeNuevoCommand>().Should().BeEmpty();
        cut.FindAll(EstadoMensaje).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_reintento_tras_un_rechazo_previo_al_envio_conserva_el_mensaje_sin_repetir_la_baja(bool retirada)
    {
        var cut = await RedactarAsync(retirada);
        _mediador.ResultadoMensaje = Result.Fallo<Guid>(Error.Crear("Email.EnvioCerrado", "Sin envío."));
        await PulsarAsync(cut, retirada ? Baja : "Finalizar", ".modal-pie");
        cut.Find(EstadoMensaje).TextContent.Should().Contain(retirada ? "Se ha retirado" : "Se ha finalizado").And.Contain(Correo);
        var orden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(EnviarMensajeNuevoCommand), orden);
        _mediador.ResultadoMensaje = Result.Exito(Guid.NewGuid());
        var reintentar = cut.FindComponents<Boton>()
            .Single(b => b.FindAll("button").Any(boton => boton.TextContent.Trim() == Reintentar)).Instance.OnClick;
        var envio = PulsarAsync(cut, Reintentar, EstadoMensaje);
        try
        {
            cut.WaitForAssertion(() => _mediador.Enviadas.OfType<EnviarMensajeNuevoCommand>().Should().HaveCount(2));
            await cut.InvokeAsync(() => reintentar.InvokeAsync(null));
        }
        finally
        {
            orden.TrySetResult();
            await envio;
        }
        await cut.InvokeAsync(() => reintentar.InvokeAsync(null));
        var mensajes = _mediador.Enviadas.OfType<EnviarMensajeNuevoCommand>().ToArray();
        mensajes.Should().HaveCount(2);
        mensajes[1].Should().BeSameAs(mensajes[0]);
        _mediador.Enviadas.Count(x => x is CerrarContratoAccesoCommand or RetirarParticipacionContratoAccesoCommand).Should().Be(1);
        cut.FindAll(EstadoMensaje).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Conversacion.HiloDeOtroTitular")]
    [InlineData("Integraciones.Microsoft365.ErrorRed")]
    public async Task Una_posible_aceptacion_del_correo_no_ofrece_duplicarlo(string codigo)
    {
        var cut = await RedactarAsync();
        _mediador.ResultadoMensaje = Result.Fallo<Guid>(Error.Crear(codigo, "Fallo."));
        await PulsarAsync(cut, "Finalizar", ".modal-pie");
        cut.Find(EstadoMensaje).TextContent.Should().Contain("Revisa la carpeta de enviados").And.NotContain(Reintentar);
    }

    [Fact]
    public async Task La_retirada_de_otra_Empresa_no_hereda_el_correo_de_la_primera()
    {
        var cut = await AbrirAsync([_primera with { CorreoComunicaciones = Correo }, _segunda]);
        await PulsarAsync(cut, Baja, $"{Panel} tbody tr:last-child");
        cut.Find("[role=dialog]").TextContent.Should().Contain("No hay un contacto válido").And.NotContain(Correo);
        cut.FindAll("[data-pieza=mensaje-salida]").Should().BeEmpty();
        await PulsarAsync(cut, Baja, ".modal-pie");
        _mediador.Enviadas.OfType<RetirarParticipacionContratoAccesoCommand>().Should().ContainSingle()
            .Which.ParticipacionId.Should().Be(_segunda.Id);
        _mediador.Enviadas.OfType<EnviarMensajeNuevoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task El_cambio_de_Tenant_entre_cierre_y_envio_impide_enviar_desde_otro_Tenant()
    {
        var cut = await RedactarAsync();
        var orden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(CerrarContratoAccesoCommand), orden);
        var envio = PulsarAsync(cut, "Finalizar", ".modal-pie");
        try
        {
            cut.WaitForAssertion(() => _mediador.Enviadas.OfType<CerrarContratoAccesoCommand>().Should().ContainSingle());
            _tenant.TenantId = Guid.NewGuid();
        }
        finally
        {
            orden.TrySetResult();
            await envio;
        }
        _mediador.Enviadas.OfType<EnviarMensajeNuevoCommand>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_envio_en_vuelo_no_deja_el_reintento_en_otra_visita(bool retirada)
    {
        var cut = await RedactarAsync(retirada);
        var orden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Espera = (typeof(EnviarMensajeNuevoCommand), orden);
        _mediador.ResultadoMensaje = Result.Fallo<Guid>(Error.Crear("Email.EnvioCerrado", "Sin envío."));
        var envio = PulsarAsync(cut, retirada ? Baja : "Finalizar", ".modal-pie");
        try
        {
            cut.WaitForAssertion(() => _mediador.Enviadas.OfType<EnviarMensajeNuevoCommand>().Should().ContainSingle());
            CambiarDeContrato(cut, volver: true);
        }
        finally
        {
            orden.TrySetResult();
            await envio;
        }
        cut.FindAll(EstadoMensaje).Should().BeEmpty();
        _mediador.Enviadas.OfType<EnviarMensajeNuevoCommand>().Should().ContainSingle();
    }
}
