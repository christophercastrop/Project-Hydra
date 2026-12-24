using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CaeManager.Web.Tests;

/// <summary>
/// clipboard.js resolvía su promesa aunque el respaldo con
/// <c>document.execCommand('copy')</c> devolviera <c>false</c> (permisos o
/// política del navegador) — BotonCopiar anunciaba «Se copió…» sin haber
/// copiado nada, y en Claves API eso significa perder la clave sin aviso,
/// porque el modal la borra al confirmar «Ya la copié». Lo que se prueba
/// aquí es el contrato en el lado de C#: un fallo del interop nunca produce
/// el toast de éxito, con control positivo del caso que sí copia. El
/// interop real del portapapeles (execCommand, Clipboard API) no se observa
/// bajo bUnit — de eso no hay evidencia aquí, solo de que BotonCopiar
/// reacciona bien a lo que el módulo le devuelva.
/// </summary>
public class BotonCopiarTests : BunitContext
{
    [Fact]
    public async Task El_dni_confirma_la_copia_con_toast_y_check_durante_1600_ms()
    {
        var reloj = new RelojManual();
        Services.AddSingleton<TimeProvider>(reloj);
        var modulo = JSInterop.SetupModule(Modulo);
        modulo.SetupVoid("copiarAlPortapapeles", _ => true).SetVoidResult();
        var cut = Render<BotonCopiar>(p => p.Add(c => c.Valor, "12345678Z")
            .Add(c => c.Texto, "12345678Z").Add(c => c.EnLinea, true)
            .Add(c => c.ConfirmarConIcono, true)
            .Add(c => c.MensajeExito, "DNI 12345678Z copiado al portapapeles"));
        await cut.Find("button").ClickAsync(new MouseEventArgs());
        Toasts().Should().ContainSingle(t => t.Mensaje == "DNI 12345678Z copiado al portapapeles");
        cut.Find(".boton-copiar-confirmacion svg polyline").GetAttribute("points").Should().Be("20 6 9 17 4 12");

        reloj.Avanzar(TimeSpan.FromMilliseconds(1599));
        reloj.Pendientes.Should().Be(1, "la confirmación sigue contando su tiempo con el reloj inyectado");
        cut.FindAll(".boton-copiar-confirmacion").Should().ContainSingle();

        reloj.Avanzar(TimeSpan.FromMilliseconds(1));
        reloj.Pendientes.Should().Be(0);
        cut.WaitForAssertion(() => cut.FindAll(".boton-copiar-confirmacion").Should().BeEmpty());
    }

    [Fact]
    public async Task Sin_reloj_registrado_la_confirmacion_tambien_desaparece()
    {
        var modulo = JSInterop.SetupModule(Modulo);
        modulo.SetupVoid("copiarAlPortapapeles", _ => true).SetVoidResult();
        var cut = Render<BotonCopiar>(p => p.Add(c => c.Valor, "12345678Z").Add(c => c.ConfirmarConIcono, true));

        await cut.Find("button").ClickAsync(new MouseEventArgs());

        // Solo se exige que acabe desapareciendo: cuánto dura lo fija el test del reloj manual.
        Toasts().Should().ContainSingle();
        cut.WaitForAssertion(() => cut.FindAll(".boton-copiar-confirmacion").Should().BeEmpty());
    }

    /// <summary>
    /// Reloj que solo avanza cuando el test lo pide. Con el del sistema, el test dormía 800 ms y exigía que el icono siguiera:
    /// con la máquina cargada esos 800 ms reales pasaban de los 1600 de la confirmación.
    /// </summary>
    private sealed class RelojManual : TimeProvider
    {
        private readonly List<Temporizador> _temporizadores = [];
        private TimeSpan _ahora;

        public int Pendientes
        {
            get { lock (_temporizadores) return _temporizadores.Count; }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_temporizadores)
            {
                var temporizador = new Temporizador(this, () => callback(state), _ahora + dueTime);
                _temporizadores.Add(temporizador);
                return temporizador;
            }
        }

        public void Avanzar(TimeSpan intervalo)
        {
            List<Temporizador> vencidos;
            lock (_temporizadores)
            {
                _ahora += intervalo;
                vencidos = _temporizadores.Where(t => t.Vence <= _ahora).ToList();
                _temporizadores.RemoveAll(vencidos.Contains);
            }

            foreach (var vencido in vencidos)
                vencido.Disparar();
        }

        private sealed class Temporizador(RelojManual reloj, Action disparar, TimeSpan vence) : ITimer
        {
            public TimeSpan Vence => vence;

            public void Disparar() => disparar();

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose()
            {
                lock (reloj._temporizadores) reloj._temporizadores.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private const string Modulo = "./js/clipboard.js";

    public BotonCopiarTests()
    {
        Services.AddSingleton<ToastService>();
    }

    private IReadOnlyList<ToastMensaje> Toasts() => Services.GetRequiredService<ToastService>().Mensajes;

    [Fact]
    public async Task Cuando_el_interop_copia_de_verdad_anuncia_exito()
    {
        var modulo = JSInterop.SetupModule(Modulo);
        modulo.SetupVoid("copiarAlPortapapeles", _ => true).SetVoidResult();

        var cut = Render<BotonCopiar>(p => p.Add(c => c.Valor, "12345678Z").Add(c => c.Etiqueta, "el DNI"));
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        modulo.VerifyInvoke("copiarAlPortapapeles").Arguments.Should().Equal("12345678Z");
        Toasts().Should().ContainSingle(t => t.Tono == TonoToast.Exito && t.Mensaje.Contains("el DNI"));
    }

    [Fact]
    public async Task Cuando_el_interop_falla_nunca_anuncia_exito()
    {
        var modulo = JSInterop.SetupModule(Modulo);
        modulo.SetupVoid("copiarAlPortapapeles", _ => true)
            .SetException(new JSException("execCommand(\"copy\") devolvió false."));

        var cut = Render<BotonCopiar>(p => p.Add(c => c.Valor, "12345678Z").Add(c => c.Etiqueta, "el DNI"));
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        Toasts().Should().ContainSingle(t => t.Tono == TonoToast.Error && t.Mensaje.Contains("el DNI"));
        Toasts().Should().NotContain(t => t.Tono == TonoToast.Exito, "un fallo del interop nunca puede colarse como éxito");
    }

    [Fact]
    public async Task El_fallo_con_Valor_visible_en_pantalla_sugiere_copiarlo_a_mano()
    {
        var modulo = JSInterop.SetupModule(Modulo);
        modulo.SetupVoid("copiarAlPortapapeles", _ => true).SetException(new JSException("fallo simulado"));

        var cut = Render<BotonCopiar>(p => p.Add(c => c.Valor, "clave-generada").Add(c => c.Etiqueta, "la clave API"));
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        Toasts().Should().ContainSingle().Which.Mensaje.Should().Contain("Selecciónalo y cópialo a mano");
    }

    [Fact]
    public async Task El_fallo_con_ValorAsync_no_sugiere_copiar_a_mano_porque_nada_esta_visible()
    {
        // ValorAsync es el caso de DEC-53/DEC-62 (p. ej. una contraseña): el
        // valor no se precarga ni se pinta en pantalla, así que no hay nada
        // que seleccionar a mano si falla la copia.
        var modulo = JSInterop.SetupModule(Modulo);
        modulo.SetupVoid("copiarAlPortapapeles", _ => true).SetException(new JSException("fallo simulado"));

        var cut = Render<BotonCopiar>(p => p
            .Add(c => c.ValorAsync, () => Task.FromResult<string?>("s3cr3t"))
            .Add(c => c.Etiqueta, "la contraseña"));
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        var mensaje = Toasts().Should().ContainSingle().Which.Mensaje;
        mensaje.Should().Contain("la contraseña").And.NotContain("Selecciónalo y cópialo a mano");
    }

    private IRenderedComponent<BotonCopiar> IdentificadorEnLinea(string? termino) =>
        Render<BotonCopiar>(p => p
            .Add(c => c.EnLinea, true)
            .Add(c => c.Valor, "12345678Z")
            .Add(c => c.Texto, "12345678Z")
            .Add(c => c.Etiqueta, "el DNI")
            .Add(c => c.NombreAccesible, "Copiar el DNI 12345678Z")
            .Add(c => c.TerminoResaltado, termino));

    /// <summary>
    /// Resaltado de la búsqueda sobre un identificador copiable: la marca solo cambia lo que se ve.
    /// El clic cae en el <c>&lt;mark&gt;</c> —es lo que hay bajo el cursor— y lo que se copia sigue
    /// saliendo de <c>Valor</c>, entero, no del trozo marcado ni del DOM.
    /// </summary>
    [Fact]
    public async Task Con_termino_resaltado_el_clic_sobre_la_marca_copia_el_valor_integro()
    {
        var modulo = JSInterop.SetupModule(Modulo);
        modulo.SetupVoid("copiarAlPortapapeles", _ => true).SetVoidResult();

        var cut = IdentificadorEnLinea("5678");
        var marca = cut.Find("button mark");
        marca.TextContent.Should().Be("5678");

        await marca.ClickAsync(new MouseEventArgs());

        modulo.VerifyInvoke("copiarAlPortapapeles").Arguments.Should().Equal("12345678Z");
        Toasts().Should().ContainSingle(t => t.Tono == TonoToast.Exito && t.Mensaje.Contains("el DNI"));
    }

    [Fact]
    public void Con_termino_resaltado_el_nombre_accesible_y_el_texto_del_boton_no_cambian()
    {
        JSInterop.SetupModule(Modulo);

        var sinTermino = IdentificadorEnLinea(null).Find("button");
        var conTermino = IdentificadorEnLinea("5678").Find("button");

        sinTermino.QuerySelectorAll("mark").Should().BeEmpty("sin término el botón se pinta como antes");
        conTermino.QuerySelectorAll("mark").Should().ContainSingle();

        conTermino.TextContent.Should().Be("12345678Z").And.Be(sinTermino.TextContent);
        conTermino.GetAttribute("aria-label").Should().Be("Copiar el DNI 12345678Z").And.Be(sinTermino.GetAttribute("aria-label"));
        conTermino.GetAttribute("title").Should().Be("Copiar 12345678Z", "el title de .copia en las maquetas 360 es «Copiar {valor}»")
            .And.Be(sinTermino.GetAttribute("title"));
    }

    [Fact]
    public void Con_titulo_fijo_el_title_nombra_el_dato_y_el_texto_sigue_siendo_el_valor()
    {
        JSInterop.SetupModule(Modulo);

        var boton = Render<BotonCopiar>(p => p
            .Add(c => c.EnLinea, true)
            .Add(c => c.Valor, "B12345678")
            .Add(c => c.Texto, "B12345678")
            .Add(c => c.Titulo, "Copiar el CIF")).Find("button");

        boton.GetAttribute("title").Should().Be("Copiar el CIF", "la maqueta de Subcontrata 360 nombra el dato en el CIF");
        boton.TextContent.Should().Be("B12345678");
    }

    [Fact]
    public void Con_icono_el_boton_en_linea_lleva_el_icono_de_copiar_tras_el_dato_y_sin_el_rotulo_Copiar()
    {
        JSInterop.SetupModule(Modulo);

        var boton = Render<BotonCopiar>(p => p
            .Add(c => c.EnLinea, true)
            .Add(c => c.ConIcono, true)
            .Add(c => c.Valor, "B12345678")
            .Add(c => c.Texto, "B12345678")).Find("button");

        boton.ClassList.Should().Contain("boton-copiar-con-icono");
        boton.QuerySelector(".boton-copiar-icono svg").Should().NotBeNull("la maqueta «Empresa 360» pinta el valor y a su lado el icono de copiar");
        boton.TextContent.Should().Contain("B12345678").And.NotContain("Copiar");
    }

    [Fact]
    public void Sin_icono_el_boton_en_linea_no_lo_pinta()
    {
        JSInterop.SetupModule(Modulo);

        var boton = Render<BotonCopiar>(p => p
            .Add(c => c.EnLinea, true).Add(c => c.Valor, "B12345678").Add(c => c.Texto, "B12345678")).Find("button");

        boton.QuerySelector(".boton-copiar-icono").Should().BeNull();
    }
}
