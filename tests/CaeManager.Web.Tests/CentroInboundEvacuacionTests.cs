using System.Globalization;
using Bunit;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Web.Features.Inbound.CentroInbound.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CaeManager.Web.Tests;

/// <summary>
/// La lista de evacuación desde la ficha del Centro. Quién puede obtenerla lo decide la consulta y lo fijan sus pruebas de
/// Application: aquí se prueba lo que la pantalla hace con cada respuesta.
/// </summary>
public partial class CentroInboundPantallasTests
{
    private static ListaEvacuacionDto ListaDeEvacuacion() =>
        new(new DateTime(2026, 12, 24, 14, 30, 0, DateTimeKind.Utc), 1, "Lista"u8.ToArray());

    private ModuloDeEvacuacion PrepararDescarga()
    {
        var modulo = new ModuloDeEvacuacion();
        Services.AddSingleton<IJSRuntime>(new JsConModuloDeEvacuacion(JSInterop.JSRuntime, modulo));
        Preparar(contratos: Contrato());
        return modulo;
    }

    [Theory]
    [InlineData("es-ES", "Descargar lista de evacuación")]
    [InlineData("ca-ES", "Descarregar llista d'evacuació")]
    public async Task La_ficha_descarga_la_lista_de_evacuacion_de_su_Centro(string idioma, string rotulo)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var modulo = PrepararDescarga();
            _mediador.Evacuacion = () => Task.FromResult<ListaEvacuacionDto?>(ListaDeEvacuacion());
            var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
            var boton = cut.Find("[data-accion=descargar-evacuacion]");
            boton.TextContent.Trim().Should().Be(rotulo);
            cut.Find("[data-pieza=aviso-evacuacion]").TextContent.Should().Contain(idioma == "es-ES"
                ? "solo incluye a quien tiene una entrada registrada"
                : "només inclou qui té una entrada registrada");
            _mediador.PeticionesEvacuacion.Should().BeEmpty("abrir la ficha no genera la lista ni deja constancia de una descarga");

            await boton.ClickAsync(new());

            await cut.WaitForAssertionAsync(() => modulo.Guardadas.Should().ContainSingle(), Plazo);
            _mediador.PeticionesEvacuacion.Should().Equal(new ObtenerListaEvacuacionDelCentroQuery(CentroId));
            var preparada = modulo.Preparadas.Should().ContainSingle().Subject;
            preparada.Identificador.Should().Be("prepararFichero");
            preparada.Argumentos[0].Should().BeOfType<DotNetStreamReference>();
            preparada.Argumentos[1].Should().Be("text/plain; charset=utf-8");
            modulo.Guardadas[0].Nombre.Should().Be("evacuacion-20261224-143000Z.txt");
            modulo.Guardadas[0].Seccion.Should().BeOfType<ElementReference>();
            cut.FindAll(".alerta-formulario").Should().BeEmpty();
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_el_servidor_no_entrega_la_lista_la_ficha_lo_dice_y_no_descarga_nada(bool excepcion)
    {
        var modulo = PrepararDescarga();
        _mediador.Evacuacion = () => excepcion
            ? Task.FromException<ListaEvacuacionDto?>(new InvalidOperationException("fallo simulado"))
            : Task.FromResult<ListaEvacuacionDto?>(null);
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        await cut.Find("[data-accion=descargar-evacuacion]").ClickAsync(new());

        await cut.WaitForAssertionAsync(() => cut.Find(".alerta-formulario").TextContent
            .Should().Contain("No se ha descargado la lista de evacuación"), Plazo);
        modulo.Preparadas.Should().BeEmpty();
        modulo.Guardadas.Should().BeEmpty();
        cut.FindAll("[role=tab]").Should().HaveCount(4, "el rechazo no quita la ficha");
    }

    [Theory]
    [InlineData("mientras se genera")]
    [InlineData("mientras llega al navegador")]
    public async Task La_lista_de_un_Centro_que_ya_no_esta_en_pantalla_no_se_guarda(string momento)
    {
        var modulo = PrepararDescarga();
        var suelta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Lo avisa el doble que se queda esperando: ni apuntar la petición ni retenerla repintan, así que WaitForAssertion no
        // volvería a mirar.
        var enEspera = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Evacuacion = async () =>
        {
            if (momento == "mientras se genera")
            {
                enEspera.SetResult();
                await suelta.Task;
            }
            return ListaDeEvacuacion();
        };
        if (momento == "mientras llega al navegador")
            (modulo.Retener, modulo.AlRetener) = (suelta, enEspera);
        var otro = Guid.NewGuid();
        _mediador.OtroCentro = otro;
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        var pulsacion = cut.Find("[data-accion=descargar-evacuacion]").ClickAsync(new());
        await enEspera.Task.WaitAsync(Plazo);
        _mediador.PeticionesEvacuacion.Should().ContainSingle();
        if (modulo.Retener is not null)
            modulo.Preparadas.Should().ContainSingle();

        cut.Render(p => p.Add(c => c.CentroId, otro));
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Almacén Sur"), Plazo);
        suelta.SetResult();
        await pulsacion;

        modulo.Guardadas.Should().BeEmpty();
        cut.FindAll(".alerta-formulario").Should().BeEmpty();
    }

    [Fact]
    public async Task La_descarga_pendiente_de_otro_Centro_no_bloquea_ni_libera_el_boton_del_que_esta_en_pantalla()
    {
        var modulo = PrepararDescarga();
        TaskCompletionSource[] sueltas = [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];
        TaskCompletionSource[] enEspera = [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];
        var peticion = 0;
        _mediador.Evacuacion = async () =>
        {
            var actual = peticion++;
            enEspera[actual].SetResult();
            await sueltas[actual].Task;
            return ListaDeEvacuacion();
        };
        var otro = Guid.NewGuid();
        _mediador.OtroCentro = otro;
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        var primera = cut.Find("[data-accion=descargar-evacuacion]").ClickAsync(new());
        await enEspera[0].Task.WaitAsync(Plazo);

        cut.Render(p => p.Add(c => c.CentroId, otro));
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Almacén Sur"), Plazo);
        cut.Find("[data-accion=descargar-evacuacion]").HasAttribute("disabled").Should().BeFalse();
        var segunda = cut.Find("[data-accion=descargar-evacuacion]").ClickAsync(new());
        await enEspera[1].Task.WaitAsync(Plazo);

        sueltas[0].SetResult();
        await primera;

        cut.Find("[data-accion=descargar-evacuacion]").HasAttribute("disabled").Should().BeTrue("la de este Centro sigue en curso");
        modulo.Guardadas.Should().BeEmpty();
        sueltas[1].SetResult();
        await segunda;
        modulo.Guardadas.Should().ContainSingle();
        _mediador.PeticionesEvacuacion.Should().Equal(
            new ObtenerListaEvacuacionDelCentroQuery(CentroId), new ObtenerListaEvacuacionDelCentroQuery(otro));
    }

    [Fact]
    public async Task El_modulo_de_descarga_que_llega_con_la_ficha_ya_cerrada_se_libera()
    {
        var modulo = PrepararDescarga();
        modulo.RetenerImportacion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Evacuacion = () => Task.FromResult<ListaEvacuacionDto?>(ListaDeEvacuacion());
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        var pulsacion = cut.Find("[data-accion=descargar-evacuacion]").ClickAsync(new());
        await modulo.AlImportar.Task.WaitAsync(Plazo);

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        modulo.RetenerImportacion.SetResult();
        await pulsacion;

        modulo.Liberaciones.Should().Be(1);
        modulo.Preparadas.Should().BeEmpty();
    }

    // El módulo de descarga, a mano: bUnit no deja retener una llamada que devuelve otra referencia de JavaScript.
    private sealed class ModuloDeEvacuacion : IJSObjectReference
    {
        public List<(string Identificador, object?[] Argumentos)> Preparadas { get; } = [];
        public List<(string Nombre, object? Seccion)> Guardadas { get; } = [];
        public TaskCompletionSource? Retener { get; set; }
        /// <summary>Se completa cuando la transferencia ya está apuntada y retenida.</summary>
        public TaskCompletionSource? AlRetener { get; set; }
        public TaskCompletionSource? RetenerImportacion { get; set; }
        public TaskCompletionSource AlImportar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Liberaciones { get; private set; }

        public async ValueTask<IJSObjectReference> ImportarAsync()
        {
            AlImportar.TrySetResult();
            if (RetenerImportacion is { } retenida)
                await retenida.Task;
            return this;
        }
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Preparadas.Add((identifier, args!));
            if (Retener is { } retenida)
            {
                AlRetener?.TrySetResult();
                await retenida.Task;
            }
            return (TValue)(object)new FicheroPreparado(this);
        }

        public ValueTask DisposeAsync()
        {
            Liberaciones++;
            return ValueTask.CompletedTask;
        }

        private sealed class FicheroPreparado(ModuloDeEvacuacion modulo) : IJSObjectReference
        {
            public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
                InvokeAsync<TValue>(identifier, CancellationToken.None, args);

            public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            {
                if (identifier != "descargar" || args is not [string nombre, var seccion])
                    throw new InvalidOperationException(identifier);
                modulo.Guardadas.Add((nombre, seccion));
                return ValueTask.FromResult(default(TValue)!);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class JsConModuloDeEvacuacion(IJSRuntime resto, ModuloDeEvacuacion modulo) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            identifier == "import" && args is ["./js/descarga-pdf-unido.js"]
                ? (TValue)await modulo.ImportarAsync()
                : await resto.InvokeAsync<TValue>(identifier, cancellationToken, args);
    }
}
