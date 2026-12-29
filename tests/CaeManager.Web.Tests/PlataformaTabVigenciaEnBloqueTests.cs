using CaeManager.Application.Common;
using Bunit;
using CaeManager.Application.Documentos.Commands;
using CaeManager.Application.Documentos.Commands.ConfirmarVigenciaAcreditacion;
using CaeManager.Application.Documentos.Commands.RestaurarAnotacionAcreditacion;
using CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesPorProveedor;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Documentos.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// D-23: «Anotar vigencia» en bloque en la pestaña Plataformas CAE. La pantalla
/// no tiene comando propio: despacha ConfirmarVigenciaAcreditacionCommand por
/// cada fila marcada, así que cada una pasa por la misma autorización y el mismo
/// alcance que anotarla de una en una. Observa los comandos despachados y el
/// resumen de la cabecera; no observa la autorización real del handler.
/// </summary>
public sealed class PlataformaTabVigenciaEnBloqueTests : BunitContext
{
    private readonly Mediador _mediador = new();
    private readonly ToastService _toasts = new();

    public PlataformaTabVigenciaEnBloqueTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton(_toasts);
        Services.AddLocalization();
    }

    [Fact]
    public void La_cabecera_cuenta_las_aceptadas_sin_vigencia()
    {
        var cut = Render<PlataformaTab>();

        cut.Find(".plataforma-proveedor-resumen").TextContent.Should().Contain("2 validada(s) sin vigencia");
    }

    [Fact]
    public async Task Anotar_vigencia_en_bloque_manda_el_comando_unitario_por_cada_fila_marcada()
    {
        var cut = Render<PlataformaTab>();

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Seleccionar sin vigencia").ClickAsync(new MouseEventArgs());
        await cut.FindAll("button").Single(b => b.TextContent.Contains("Anotar vigencia (2)")).ClickAsync(new MouseEventArgs());

        var fecha = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de vencimiento");
        await cut.InvokeAsync(() => fecha.Instance.ValorChanged.InvokeAsync("2027-03-01"));
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Guardar vigencia").ClickAsync(new MouseEventArgs());

        var comandos = _mediador.Recibidas.OfType<ConfirmarVigenciaAcreditacionCommand>().ToList();
        comandos.Should().HaveCount(2);
        comandos.Select(c => c.AcreditacionId).Should().BeEquivalentTo(_mediador.SinVigenciaIds);
        comandos.Should().OnlyContain(c => c.Vigencia.FechaVencimiento == new DateOnly(2027, 3, 1));
        comandos.Should().OnlyContain(c => c.SoloSinConfirmar);
        comandos.Should().OnlyContain(c => c.VersionEsperada == _mediador.VersionVista(c.AcreditacionId), "va con la versión que se vio al abrir");
    }

    [Fact]
    public async Task Tras_anotar_en_bloque_el_aviso_ofrece_Deshacer_y_devuelve_cada_recibo_a_su_comando()
    {
        var cut = await AbrirVigenciaEnBloqueConFechaAsync();
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Guardar vigencia").ClickAsync(new MouseEventArgs());

        var aviso = _toasts.Mensajes.Single(t => t.TextoAccion == "Deshacer");
        await cut.InvokeAsync(aviso.OnAccion!);

        var restauraciones = _mediador.Recibidas.OfType<RestaurarAnotacionAcreditacionCommand>().ToList();
        restauraciones.Should().HaveCount(2);
        restauraciones.Select(r => r.AcreditacionId).Should().BeEquivalentTo(_mediador.SinVigenciaIds);
        restauraciones.Should().OnlyContain(r => r.EstadoPrevio == EstadoAcreditacion.Subida
            && r.VigenciaPrevia == VigenciaEnPlataforma.SinConfirmar && r.VersionEsperada == _mediador.VersionDe(r.AcreditacionId),
            "se devuelve el recibo que dio el servidor, no lo que la pantalla tenía cargado");
    }

    [Fact]
    public async Task Si_el_servidor_rechaza_deshacer_el_aviso_dice_por_que_y_no_recarga_en_falso()
    {
        var cut = await AbrirVigenciaEnBloqueConFechaAsync();
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Guardar vigencia").ClickAsync(new MouseEventArgs());
        _mediador.FallaRestaurarCon = "No se puede deshacer: esta acreditación cambió.";

        await cut.InvokeAsync(_toasts.Mensajes.Single(t => t.TextoAccion == "Deshacer").OnAccion!);

        _toasts.Mensajes.Should().Contain(t => t.Mensaje.Contains("0 de 2 deshechas") && t.Mensaje.Contains("cambió") && t.Tono == TonoToast.Advertencia);
    }

    [Fact]
    public async Task El_Deshacer_de_la_vigencia_del_listado_recarga_aunque_el_servidor_rechace_todo()
    {
        var recargas = 0;
        var cut = Render<AnotarVigenciaEnBloque>(p => p.Add(c => c.OnAnotado, () => recargas++));
        await cut.InvokeAsync(() => cut.Instance.Abrir([(Guid.NewGuid(), Guid.NewGuid())]));
        var fecha = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de vencimiento");
        await cut.InvokeAsync(() => fecha.Instance.ValorChanged.InvokeAsync("2027-03-01"));
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Guardar vigencia").ClickAsync(new MouseEventArgs());
        recargas.Should().Be(1, "control positivo: se anotó");
        _mediador.FallaRestaurarCon = "Este documento ya fue sustituido.";

        await cut.InvokeAsync(_toasts.Mensajes.Single(t => t.TextoAccion == "Deshacer").OnAccion!);

        recargas.Should().Be(2);
    }

    private async Task<IRenderedComponent<PlataformaTab>> AbrirVigenciaEnBloqueConFechaAsync()
    {
        var cut = Render<PlataformaTab>();
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Seleccionar sin vigencia").ClickAsync(new MouseEventArgs());
        await cut.FindAll("button").Single(b => b.TextContent.Contains("Anotar vigencia (2)")).ClickAsync(new MouseEventArgs());
        var fecha = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de vencimiento");
        await cut.InvokeAsync(() => fecha.Instance.ValorChanged.InvokeAsync("2027-03-01"));
        return cut;
    }

    [Fact]
    public async Task Si_otra_persona_confirmo_una_se_anota_el_resto_y_Deshacer_no_toca_la_suya()
    {
        var cut = await AbrirVigenciaEnBloqueConFechaAsync();
        _mediador.FallaConfirmarVigenciaCon = "Alguien confirmó antes la vigencia.";
        _mediador.SoloFallaVigenciaDe = _mediador.SinVigenciaIds[0];

        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Guardar vigencia").ClickAsync(new MouseEventArgs());

        _mediador.Recibidas.OfType<ConfirmarVigenciaAcreditacionCommand>().Should().HaveCount(2)
            .And.OnlyContain(c => c.SoloSinConfirmar && c.VersionEsperada == _mediador.VersionVista(c.AcreditacionId),
                "es lo que deja al servidor conservar la que confirmó otra persona");
        _toasts.Mensajes.Should().Contain(t => t.Mensaje.Contains("Alguien confirmó antes la vigencia."));
        var aviso = _toasts.Mensajes.Single(t => t.TextoAccion == "Deshacer");
        aviso.Mensaje.Should().Contain("1 de 2");
        await cut.InvokeAsync(aviso.OnAccion!);
        _mediador.Recibidas.OfType<RestaurarAnotacionAcreditacionCommand>().Should().ContainSingle()
            .Which.AcreditacionId.Should().Be(_mediador.SinVigenciaIds[1]);
    }

    [Fact]
    public async Task Si_el_servidor_rechaza_todas_el_motivo_sale_en_el_aviso_fijo_y_el_modal_sigue_abierto_con_la_fecha()
    {
        _mediador.FallaConfirmarVigenciaCon = "La acreditación no admite vigencia.";
        var cut = await AbrirVigenciaEnBloqueConFechaAsync();

        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Guardar vigencia").ClickAsync(new MouseEventArgs());

        _mediador.Recibidas.OfType<ConfirmarVigenciaAcreditacionCommand>().Should().HaveCount(2, "control positivo: se intentó");
        cut.Find("[role=dialog] [role=alert]").TextContent.Trim().Should().Be("La acreditación no admite vigencia.");
        cut.FindAll("[role=dialog] .modal-cuerpo [role=alert]").Should().BeEmpty("el aviso va fuera del cuerpo desplazable (D-20)");
        cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de vencimiento").Instance.Valor
            .Should().Be("2027-03-01", "se puede reintentar sin reescribir");
    }

    [Fact]
    public async Task Si_todas_cambiaron_se_recarga_la_lista_y_el_modal_abierto_sigue_con_las_versiones_que_se_vieron()
    {
        var cut = await AbrirVigenciaEnBloqueConFechaAsync();
        var vistas = _mediador.SinVigenciaIds.ToDictionary(id => id, _mediador.VersionVista);
        _mediador.FallaConfirmarVigenciaCon = "Ha cambiado.";
        _mediador.CodigoDelFallo = ConcurrenciaOptimista.CodigoConflicto;
        _mediador.CambiarVersiones();
        var lecturas = _mediador.Recibidas.OfType<ObtenerAcreditacionesPorProveedorQuery>().Count();

        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Guardar vigencia").ClickAsync(new MouseEventArgs());

        _mediador.Recibidas.OfType<ObtenerAcreditacionesPorProveedorQuery>().Should().HaveCount(lecturas + 1, "se enseña lo que hay ahora");
        cut.Find("[role=dialog] [role=alert]").TextContent.Trim().Should().Be("Ha cambiado.");

        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Guardar vigencia").ClickAsync(new MouseEventArgs());
        _mediador.Recibidas.OfType<ConfirmarVigenciaAcreditacionCommand>().Should().HaveCount(4)
            .And.OnlyContain(c => c.VersionEsperada == vistas[c.AcreditacionId], "reintentar sin volver a mirar no vale para lo nuevo");
    }

    [Fact]
    public async Task El_error_de_la_fecha_vacia_se_va_al_cambiar_la_fecha_o_el_estado_y_no_deja_el_modal_sin_Escape()
    {
        var cut = Render<PlataformaTab>();
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Seleccionar sin vigencia").ClickAsync(new MouseEventArgs());
        await cut.FindAll("button").Single(b => b.TextContent.Contains("Anotar vigencia (2)")).ClickAsync(new MouseEventArgs());

        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Guardar vigencia").ClickAsync(new MouseEventArgs());
        var campo = () => cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de vencimiento");
        campo().Instance.MensajeError.Should().NotBeNullOrWhiteSpace("control positivo: la fecha vacía se rechaza en el campo");
        _mediador.Recibidas.OfType<ConfirmarVigenciaAcreditacionCommand>().Should().BeEmpty();

        await cut.InvokeAsync(() => campo().Instance.ValorChanged.InvokeAsync("2027-03-01"));
        campo().Instance.MensajeError.Should().BeNull("el error era del intento anterior; si no, el kit sigue bloqueando Escape y el clic fuera");
    }

    [Fact]
    public async Task Cancelar_con_la_fecha_escrita_pregunta_y_sin_ella_cierra()
    {
        var cut = Render<PlataformaTab>();
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Seleccionar sin vigencia").ClickAsync(new MouseEventArgs());
        await cut.FindAll("button").Single(b => b.TextContent.Contains("Anotar vigencia (2)")).ClickAsync(new MouseEventArgs());
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());
        cut.FindAll("[role=dialog]").Should().BeEmpty("sin nada escrito «Cancelar» cierra sin preguntar");

        cut = await AbrirVigenciaEnBloqueConFechaAsync();
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());

        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Descartar cambios", "con la fecha escrita «Cancelar» pregunta como la X");
    }

    // El campo de vigencia nace con la marca del padre y no la retira al nacer: abrir el modal la reinicia. Si no, una fecha a
    // medias descartada dejaría el modal siguiente con el aviso y pidiendo descartar sin haberlo tocado.
    [Fact]
    public async Task Descartar_una_fecha_a_medias_no_deja_la_marca_en_la_siguiente_apertura()
    {
        var cut = Render<PlataformaTab>();
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Seleccionar sin vigencia").ClickAsync(new MouseEventArgs());
        await cut.FindAll("button").Single(b => b.TextContent.Contains("Anotar vigencia (2)")).ClickAsync(new MouseEventArgs());
        await cut.Find("[role=dialog] input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = "15/03" });
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Descartar cambios").ClickAsync(new MouseEventArgs());
        cut.FindAll("[role=dialog]").Should().BeEmpty("control: la fecha a medias se descartó");

        await cut.FindAll("button").Single(b => b.TextContent.Contains("Anotar vigencia (2)")).ClickAsync(new MouseEventArgs());

        cut.Find("[role=dialog] input[data-campo-fecha]").GetAttribute("aria-invalid").Should().NotBe("true",
            "el modal nuevo no arrastra la marca de la apertura descartada");
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());
        cut.FindAll("[role=dialog]").Should().BeEmpty("sin nada escrito «Cancelar» cierra sin preguntar");
    }

    [Fact]
    public void Sin_nada_marcado_el_boton_en_bloque_esta_deshabilitado_y_dice_por_que()
    {
        var cut = Render<PlataformaTab>();

        var boton = cut.FindAll("button").Single(b => b.TextContent.Contains("Anotar vigencia (0)"));
        boton.HasAttribute("disabled").Should().BeTrue();
        boton.GetAttribute("title").Should().NotBeNullOrWhiteSpace();
    }

    private sealed class Mediador : IMediator
    {
        public List<object> Recibidas { get; } = [];
        public List<Guid> SinVigenciaIds { get; } = [];
        public string? FallaConfirmarVigenciaCon { get; set; }
        public Guid? SoloFallaVigenciaDe { get; set; }
        public string CodigoDelFallo { get; set; } = "vigencia.rechazada";
        public string? FallaRestaurarCon { get; set; }
        private readonly Dictionary<Guid, Guid> _versiones = [];
        public Guid VersionDe(Guid acreditacionId) => _versiones[acreditacionId];
        private IReadOnlyList<ProveedorAcreditacionesDto> _datos;

        public Mediador()
        {
            var a = Fila("Documento A", EstadoAcreditacion.Aceptada);
            var b = Fila("Documento B", EstadoAcreditacion.Aceptada);
            SinVigenciaIds.AddRange([a.AcreditacionId, b.AcreditacionId]);
            _datos =
            [
                new ProveedorAcreditacionesDto(Guid.NewGuid(), "Dokify", "dokify",
                [
                    new ClienteAcreditacionesDto(Guid.NewGuid(), "Cliente Norte S.A.",
                        [a, b, Fila("Documento C", EstadoAcreditacion.PendienteDeSubir)])
                ])
            ];
        }

        private static AcreditacionDrillDownDto Fila(string tipo, EstadoAcreditacion estado) =>
            new(Guid.NewGuid(), Guid.NewGuid(), "Iker Etxeberria", tipo, estado, null) { Version = Guid.NewGuid() };

        /// <summary>Otra persona cambia todas las acreditaciones después de que la pantalla las leyera.</summary>
        public void CambiarVersiones() => _datos = [.. _datos.Select(p => p with
        {
            Clientes = [.. p.Clientes.Select(c => c with { Documentos = [.. c.Documentos.Select(d => d with { Version = Guid.NewGuid() })] })]
        })];

        public Guid VersionVista(Guid acreditacionId) => _datos.SelectMany(p => p.Clientes).SelectMany(c => c.Documentos)
            .Single(d => d.AcreditacionId == acreditacionId).Version;

        // El recibo lo fabrica el «servidor»: el valor previo es Subida/SinConfirmar aunque la fila de la
        // pantalla diga otra cosa, que es justo lo que el test de Deshacer necesita distinguir.
        private ResultadoAnotacionAcreditacionDto Recibo(Guid id)
        {
            var version = Guid.NewGuid();
            _versiones[id] = version;
            return new ResultadoAnotacionAcreditacionDto(id, EstadoAcreditacion.Subida, VigenciaEnPlataforma.SinConfirmar, version);
        }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Recibidas.Add(request);
            object valor = request switch
            {
                ObtenerAcreditacionesPorProveedorQuery => _datos,
                ConfirmarVigenciaAcreditacionCommand c => FallaConfirmarVigenciaCon is { } motivo && (SoloFallaVigenciaDe ?? c.AcreditacionId) == c.AcreditacionId
                    ? Result.Fallo<ResultadoAnotacionAcreditacionDto>(Error.Crear(CodigoDelFallo, motivo))
                    : Result.Exito(Recibo(c.AcreditacionId)),
                RestaurarAnotacionAcreditacionCommand => FallaRestaurarCon is { } fallo ? Result.Fallo(Error.Crear("Concurrencia.Conflicto", fallo)) : Result.Exito(),
                _ => throw new NotSupportedException(request.GetType().Name)
            };
            return Task.FromResult((TResponse)valor);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }
}
