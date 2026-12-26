using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Clientes.Queries.ObtenerClientePorId;
using CaeManager.Application.Cumplimiento.Queries.ObtenerEstadoTratamientoIaActual;
using CaeManager.Application.TiposDocumento.Commands.ActualizarLecturaIaCliente;
using CaeManager.Application.TiposDocumento.Queries.ObtenerConfiguracionIaPorCliente;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Clientes.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class LecturaIaClienteGen2Tests : BunitContext
{
    /// <summary>
    /// La pagina monta AtajosListaTeclado (I-13), que importa
    /// ./js/atajos-lista.js; el recorrido por teclado se prueba aparte.
    /// </summary>
    public LecturaIaClienteGen2Tests() => JSInterop.Mode = JSRuntimeMode.Loose;

    private static readonly Guid ClienteA = Guid.Parse("d1d1d1d1-0000-0000-0000-000000000001");
    private static readonly Guid ClienteB = Guid.Parse("d2d2d2d2-0000-0000-0000-000000000002");
    private static readonly Guid TipoA = Guid.Parse("e1e1e1e1-0000-0000-0000-000000000001");
    private static readonly Guid TipoB = Guid.Parse("e2e2e2e2-0000-0000-0000-000000000002");
    private static readonly Guid TipoC = Guid.Parse("e3e3e3e3-0000-0000-0000-000000000003");

    private sealed class MediadorControlado(Func<object, CancellationToken, Task<object?>> responder) : IMediator
    {
        public List<(object Peticion, CancellationToken Token)> Enviados { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add((request, cancellationToken));
            return (TResponse)(await responder(request, cancellationToken))!;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class Escenario
    {
        public bool InstruccionTratamientoIaVigente { get; set; } = true;

        public IReadOnlyList<ConfiguracionIaTipoDocumentoDto> Tipos { get; set; } =
        [
            new(TipoA, "Certificado médico", true, null, false),
            new(TipoB, "Formación PRL", true, false, true),
            new(TipoC, "Seguro RC", false, null, false),
        ];

        public Func<object, CancellationToken, Task<object?>?> Interceptar { get; set; } = (_, _) => null;

        public Task<object?> Responder(object peticion, CancellationToken token) =>
            Interceptar(peticion, token) ?? Task.FromResult<object?>(peticion switch
            {
                ObtenerClientePorIdQuery consulta => Detalle(consulta.Id),
                ObtenerConfiguracionIaPorClienteQuery => Tipos,
                ObtenerEstadoTratamientoIaActualQuery => new EstadoTratamientoIaActualDto(InstruccionTratamientoIaVigente),
                ActualizarLecturaIaClienteCommand => Result.Exito(),
                _ => throw new NotSupportedException($"Petición no prevista: {peticion.GetType().Name}"),
            });
    }

    private static ClienteDetalleDto Detalle(Guid id) => new(id, id == ClienteB ? "Montajes Ebro S.A." : "Refrielectric S.L.", "A11111111", false, null, DateTime.UtcNow, null, Guid.NewGuid());

    private (IRenderedComponent<ConfiguracionIaCliente> Cut, MediadorControlado Mediador, ToastService Toasts) Renderizar(Escenario escenario, Guid? clienteId = null)
    {
        var mediador = new MediadorControlado(escenario.Responder);
        var toasts = new ToastService();
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddLocalization();
        Services.AddScoped<ToastService>(_ => toasts);
        var cut = Render<ConfiguracionIaCliente>(p => p.Add(x => x.ClienteId, clienteId ?? ClienteA));
        return (cut, mediador, toasts);
    }

    private static IReadOnlyList<IElement> Filas(IRenderedComponent<ConfiguracionIaCliente> cut) => cut.FindAll(".lectura-ia-tabla tbody tr");
    private static int Consultas<T>(MediadorControlado mediador) => mediador.Enviados.Count(e => e.Peticion is T);

    [Fact]
    public void Pinta_el_permiso_de_configuracion_sin_prometer_que_el_documento_se_leera()
    {
        var (cut, _, _) = Renderizar(new Escenario());

        Filas(cut).Should().HaveCount(3, "el control positivo prueba que la tabla contiene las tres filas del doble");
        Filas(cut).Select(f => f.TextContent).Should().ContainSingle(t => t.Contains("Certificado médico") && t.Contains("Heredado del Nivel 1") && t.Contains("Permitida por esta configuración"));
        Filas(cut).Select(f => f.TextContent).Should().ContainSingle(t => t.Contains("Formación PRL") && t.Contains("Sobrescrito · desactivado") && t.Contains("Bloqueada por esta configuración"));
        Filas(cut).Select(f => f.TextContent).Should().ContainSingle(t => t.Contains("Seguro RC") && t.Contains("Manda el Nivel 1") && t.Contains("Bloqueada por esta configuración"));
        cut.Find(".lectura-ia-tabla").TextContent.Should().NotContain("Se lee por IA").And.NotContain("Efecto real");
        cut.Find("p.texto-ayuda").TextContent.Should().Contain("cuyo estado no está disponible aquí");
    }

    [Fact]
    public void Expone_el_estado_real_del_Nivel_cero_sin_inventar_una_fecha_de_vigencia()
    {
        var (cut, _, _) = Renderizar(new Escenario());

        var niveles = cut.FindAll(".lectura-ia-nivel");
        niveles.Should().HaveCount(3, "el control positivo confirma que se muestran los tres niveles");
        niveles.Select(n => n.TextContent).Should().ContainSingle(t => t.Contains("Nivel 0 · Tratamiento con IA") && t.Contains("Instrucción vigente"));
        niveles.Select(n => n.TextContent).Should().ContainSingle(t => t.Contains("Nivel 1 · Configuración general") && t.Contains("2 de 3 activos") && t.Contains("no se puede reactivar abajo"));
        niveles.Select(n => n.TextContent).Should().ContainSingle(t => t.Contains("Nivel 2 · Este Cliente") && t.Contains("Estás aquí"));
    }

    [Fact]
    public async Task Los_indicadores_esperan_a_una_carga_correcta_incluso_tras_un_error()
    {
        var pendiente = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var escenario = new Escenario
        {
            Interceptar = (peticion, _) => peticion is ObtenerConfiguracionIaPorClienteQuery ? pendiente.Task : null,
        };
        var (cut, mediador, _) = Renderizar(escenario);

        void SinIndicadores()
        {
            var cabeceras = cut.FindAll(".lectura-ia-nivel-cabecera");
            cabeceras.Should().HaveCount(3);
            cabeceras[0].TextContent.Trim().Should().Be("Nivel 0 · Tratamiento con IA");
            cabeceras[1].TextContent.Trim().Should().Be("Nivel 1 · Configuración general");
        }

        SinIndicadores();
        pendiente.SetException(new InvalidOperationException("Lectura fallida"));
        cut.WaitForAssertion(() => cut.Find(".estado-vacio").TextContent.Should().Contain("No pudimos cargar la configuración"));
        SinIndicadores();

        escenario.Interceptar = (_, _) => null;
        await cut.Find(".estado-vacio-accion button").ClickAsync(new MouseEventArgs());

        Consultas<ObtenerConfiguracionIaPorClienteQuery>(mediador).Should().Be(2);
        var niveles = cut.FindAll(".lectura-ia-nivel-cabecera");
        niveles[0].TextContent.Should().Contain("Instrucción vigente");
        niveles[1].TextContent.Should().Contain("2 de 3 activos");
    }

    [Fact]
    public void Muestra_cuando_no_hay_instruccion_vigente_en_el_Nivel_cero()
    {
        var (cut, _, _) = Renderizar(new Escenario { InstruccionTratamientoIaVigente = false });

        var niveles = cut.FindAll(".lectura-ia-nivel");
        niveles.Should().HaveCount(3, "el control positivo confirma que el Nivel 0 está presente");
        niveles.Select(n => n.TextContent).Should().ContainSingle(t => t.Contains("Nivel 0 · Tratamiento con IA") && t.Contains("Sin instrucción vigente"));
    }

    [Fact]
    public void Pinta_la_marca_de_deteccion_de_personal_solo_cuando_el_DTO_la_activa()
    {
        var (cut, _, _) = Renderizar(new Escenario());

        Filas(cut).Should().HaveCount(3, "el control positivo confirma que la tabla contiene los tres tipos del doble");
        Filas(cut).Select(f => f.TextContent).Should().ContainSingle(t => t.Contains("Formación PRL") && t.Contains("También detecta personal"));
        Filas(cut).Select(f => f.TextContent).Should().ContainSingle(t => t.Contains("Certificado médico") && !t.Contains("También detecta personal"));
        cut.Find(".lectura-ia-aviso-informacion").TextContent.Should().Contain("todos los Clientes vinculados");
    }

    [Fact]
    public void Un_catalogo_vacio_tiene_su_estado_propio_y_enlace_a_tipos_de_documento()
    {
        var escenario = new Escenario { Tipos = [] };
        var (cut, _, _) = Renderizar(escenario);

        cut.Find(".estado-vacio h3").TextContent.Trim().Should().Be("No hay tipos de documento en el catálogo");
        cut.Find(".estado-vacio a").GetAttribute("href").Should().Be("/configuracion/tipos");
        cut.FindAll(".lectura-ia-tabla tbody tr").Should().BeEmpty("el estado vacío no monta una tabla sin filas");
    }

    [Fact]
    public async Task Un_fallo_del_comando_se_evaluia_y_se_muestra_en_toast_sin_recargar()
    {
        var escenario = new Escenario();
        escenario.Interceptar = (peticion, _) => peticion is ActualizarLecturaIaClienteCommand
            ? Task.FromResult<object?>(Result.Fallo(Error.Crear("LecturaIa.Fallo", "No se pudo guardar.")))
            : null;
        var (cut, mediador, toasts) = Renderizar(escenario);

        Filas(cut).Should().HaveCount(3, "el control positivo confirma que existe una casilla que activar");
        await cut.FindAll("input[type=checkbox]").First().ChangeAsync(new ChangeEventArgs { Value = false });

        Consultas<ActualizarLecturaIaClienteCommand>(mediador).Should().Be(1);
        toasts.Mensajes.Should().ContainSingle(t => t.Mensaje == "No se pudo guardar." && t.Tono == TonoToast.Error);
        Consultas<ObtenerConfiguracionIaPorClienteQuery>(mediador).Should().Be(1, "un desenlace fallido no recarga la tabla");
    }

    [Fact]
    public async Task Un_segundo_cambio_mientras_el_primero_guarda_no_envia_otro_comando()
    {
        var escenario = new Escenario();
        var comandoRetenido = new TaskCompletionSource<object?>();
        escenario.Interceptar = (peticion, _) => peticion is ActualizarLecturaIaClienteCommand ? comandoRetenido.Task : null;
        var (cut, mediador, _) = Renderizar(escenario);

        Filas(cut).Should().HaveCount(3, "el control positivo confirma que la tabla tiene una primera fila interactiva");
        var primerCambio = cut.FindAll("input[type=checkbox]").First().ChangeAsync(new ChangeEventArgs { Value = false });
        cut.FindAll("input[type=checkbox]").First().HasAttribute("disabled").Should().BeTrue("la fila queda bloqueada mientras el comando está en vuelo");
        var segundoCambio = cut.FindAll("input[type=checkbox]").First().ChangeAsync(new ChangeEventArgs { Value = true });

        Consultas<ActualizarLecturaIaClienteCommand>(mediador).Should().Be(1, "la guarda del panel, no solo el atributo disabled, evita la reentrada");
        await cut.InvokeAsync(() => comandoRetenido.SetResult(Result.Exito()));
        await primerCambio.WaitAsync(TimeSpan.FromSeconds(10));
        await segundoCambio.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Un_tipo_desactivado_en_el_Nivel_uno_no_envia_comando()
    {
        var (cut, mediador, _) = Renderizar(new Escenario());
        var filaDesactivada = Filas(cut).Single(f => f.TextContent.Contains("Seguro RC"));
        var casilla = filaDesactivada.QuerySelector("input[type=checkbox]")!;

        Filas(cut).Should().HaveCount(3, "el control positivo confirma que se muestra la fila desactivada en el Nivel 1");
        casilla.HasAttribute("disabled").Should().BeTrue("el Nivel 1 desactivado bloquea la configuración del Cliente");
        await casilla.ChangeAsync(new ChangeEventArgs { Value = true });

        Consultas<ActualizarLecturaIaClienteCommand>(mediador).Should().Be(0, "el manejador también rechaza una escritura que la interfaz bloquea");
    }

    [Fact]
    public async Task Un_comando_obsoleto_tras_A_B_A_no_afecta_la_operacion_vigente()
    {
        var escenario = new Escenario();
        var comandoAntiguo = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var comandoVigente = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ordenComando = 0;
        escenario.Interceptar = (peticion, _) =>
        {
            if (peticion is not ActualizarLecturaIaClienteCommand) return null;
            ordenComando++;
            return ordenComando == 1 ? comandoAntiguo.Task : comandoVigente.Task;
        };
        var (cut, mediador, toasts) = Renderizar(escenario);

        Filas(cut).Should().HaveCount(3, "el control positivo confirma que la primera entidad muestra una fila interactiva");
        var cambioAntiguo = cut.FindAll("input[type=checkbox]").First().ChangeAsync(new ChangeEventArgs { Value = false });
        cut.Render(p => p.Add(x => x.ClienteId, ClienteB));
        cut.Render(p => p.Add(x => x.ClienteId, ClienteA));
        Filas(cut).Should().HaveCount(3, "el retorno a la primera entidad termina su carga vigente");
        var cambioVigente = cut.FindAll("input[type=checkbox]").First().ChangeAsync(new ChangeEventArgs { Value = false });
        cut.FindAll("input[type=checkbox]").First().HasAttribute("disabled").Should().BeTrue("el nuevo comando conserva el bloqueo de su fila");

        await cut.InvokeAsync(() => comandoAntiguo.SetResult(Result.Fallo(Error.Crear("LecturaIa.Obsoleto", "No debe mostrarse."))));
        await cambioAntiguo.WaitAsync(TimeSpan.FromSeconds(10));

        toasts.Mensajes.Should().BeEmpty("el desenlace del comando obsoleto no puede notificar sobre la entidad vigente");
        Consultas<ObtenerConfiguracionIaPorClienteQuery>(mediador).Should().Be(3, "el comando obsoleto no recarga la entidad vigente");
        cut.FindAll("input[type=checkbox]").First().HasAttribute("disabled").Should().BeTrue("el finally obsoleto no libera la operación vigente");

        await cut.InvokeAsync(() => comandoVigente.SetResult(Result.Fallo(Error.Crear("LecturaIa.Vigente", "Error vigente."))));
        await cambioVigente.WaitAsync(TimeSpan.FromSeconds(10));
        toasts.Mensajes.Should().ContainSingle(t => t.Mensaje == "Error vigente." && t.Tono == TonoToast.Error);
    }

    [Fact]
    public async Task Un_comando_exitoso_obsoleto_tras_A_B_A_no_recarga_la_entidad_vigente()
    {
        var escenario = new Escenario();
        var comandoAntiguo = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var comandoVigente = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ordenComando = 0;
        escenario.Interceptar = (peticion, _) =>
        {
            if (peticion is not ActualizarLecturaIaClienteCommand) return null;
            ordenComando++;
            return ordenComando == 1 ? comandoAntiguo.Task : comandoVigente.Task;
        };
        var (cut, mediador, _) = Renderizar(escenario);

        var cambioAntiguo = cut.FindAll("input[type=checkbox]").First().ChangeAsync(new ChangeEventArgs { Value = false });
        cut.Render(p => p.Add(x => x.ClienteId, ClienteB));
        cut.Render(p => p.Add(x => x.ClienteId, ClienteA));
        Filas(cut).Should().HaveCount(3, "el control positivo confirma que A vuelve a estar cargado antes del segundo comando");
        var cambioVigente = cut.FindAll("input[type=checkbox]").First().ChangeAsync(new ChangeEventArgs { Value = false });

        await cut.InvokeAsync(() => comandoAntiguo.SetResult(Result.Exito()));
        await cambioAntiguo.WaitAsync(TimeSpan.FromSeconds(10));

        Consultas<ObtenerConfiguracionIaPorClienteQuery>(mediador).Should().Be(3, "el éxito del comando obsoleto no recarga A de nuevo");
        cut.FindAll("input[type=checkbox]").First().HasAttribute("disabled").Should().BeTrue("el finally obsoleto no libera el comando vigente");

        await cut.InvokeAsync(() => comandoVigente.SetResult(Result.Fallo(Error.Crear("LecturaIa.Vigente", "Error vigente."))));
        await cambioVigente.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Cambiar_de_Cliente_empresarial_reinicia_la_operacion_y_descarta_la_carga_anterior()
    {
        var escenario = new Escenario();
        var configuracionA = new TaskCompletionSource<object?>();
        escenario.Interceptar = (peticion, _) => peticion is ObtenerConfiguracionIaPorClienteQuery { ClienteId: var id } && id == ClienteA
            ? configuracionA.Task
            : null;
        var (cut, mediador, _) = Renderizar(escenario);

        Consultas<ObtenerConfiguracionIaPorClienteQuery>(mediador).Should().Be(1, "el control positivo confirma que la primera carga quedó retenida");
        cut.Render(p => p.Add(x => x.ClienteId, ClienteB));
        mediador.Enviados.Where(e => e.Peticion is ObtenerClientePorIdQuery or ObtenerConfiguracionIaPorClienteQuery or ObtenerEstadoTratamientoIaActualQuery)
            .Should().Contain(e => e.Token.IsCancellationRequested, "el ciclo anterior se cancela al cambiar de Cliente");
        await cut.InvokeAsync(() => configuracionA.SetResult((IReadOnlyList<ConfiguracionIaTipoDocumentoDto>)[new ConfiguracionIaTipoDocumentoDto(TipoA, "Obsoleto", true, null, false)]));

        Consultas<ObtenerConfiguracionIaPorClienteQuery>(mediador).Should().Be(2);
        Filas(cut).Should().HaveCount(3, "la segunda entidad recibió los datos vigentes del doble");
        Filas(cut).Select(f => f.TextContent).Should().OnlyContain(t => !t.Contains("Obsoleto"));
        cut.Find(".cabecera-pagina h1").TextContent.Should().Contain("Montajes Ebro S.A.");
    }

    [Fact]
    public async Task Al_desechar_el_componente_se_cancelan_las_tres_consultas_de_carga()
    {
        var escenario = new Escenario();
        var cargaRetenida = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        escenario.Interceptar = (peticion, _) => peticion is ObtenerClientePorIdQuery or ObtenerConfiguracionIaPorClienteQuery or ObtenerEstadoTratamientoIaActualQuery
            ? cargaRetenida.Task
            : null;
        var (cut, mediador, _) = Renderizar(escenario);
        var tokensCarga = mediador.Enviados
            .Where(e => e.Peticion is ObtenerClientePorIdQuery or ObtenerConfiguracionIaPorClienteQuery or ObtenerEstadoTratamientoIaActualQuery)
            .Select(e => e.Token)
            .ToList();

        tokensCarga.Should().HaveCount(3, "el control positivo confirma que el ciclo inició las tres consultas");
        await CierreDePagina.CerrarPaginaAsync(cut, this);

        tokensCarga.Should().OnlyContain(token => token.IsCancellationRequested, "Dispose cancela el ciclo de carga antes de liberar sus recursos");
    }

    // ------------------------------------------------ atajos de lista (I-13)

    private static Task Atajo(IRenderedComponent<ConfiguracionIaCliente> cut, string tecla) =>
        cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.RecibirAtajo(tecla));

    private static List<string> TiposEnfocados(IRenderedComponent<ConfiguracionIaCliente> cut) =>
        cut.FindAll("tbody tr.fila-enfocada")
            // La celda lleva, además del nombre, la marca "También detecta
            // personal" cuando aplica: se compara solo el nombre del tipo.
            .Select(tr => tr.QuerySelectorAll("td")[0].ChildNodes[0].TextContent.Trim()).ToList();

    /// <summary>I-13: "j" y "k" recorren los tipos de documento de la tabla.</summary>
    [Fact]
    public async Task j_y_k_recorren_los_tipos_de_documento()
    {
        var (cut, _, _) = Renderizar(new Escenario());

        TiposEnfocados(cut).Should().BeEmpty();

        await Atajo(cut, "j");
        TiposEnfocados(cut).Should().Equal(["Certificado médico"]);

        await Atajo(cut, "j");
        TiposEnfocados(cut).Should().Equal(["Formación PRL"]);

        await Atajo(cut, "k");
        TiposEnfocados(cut).Should().Equal(["Certificado médico"]);

        await Atajo(cut, "k");
        TiposEnfocados(cut).Should().Equal(["Certificado médico"], "la primera fila es el tope");
    }

    /// <summary>
    /// "x" NO toca la casilla de la fila, y es lo importante aqui: esa casilla
    /// no es de seleccion, es el interruptor de nivel 2, y marcarla cambiaria
    /// la configuracion del Cliente empresarial. Tampoco hay ficha que abrir
    /// con "Enter".
    /// </summary>
    [Theory]
    [InlineData("Enter")]
    [InlineData("x")]
    public async Task Ni_Enter_ni_x_tocan_el_interruptor_de_nivel_2(string tecla)
    {
        var (cut, mediador, _) = Renderizar(new Escenario());
        await Atajo(cut, "j");
        var marcadasAntes = cut.FindAll("tbody input[type=checkbox]").Count(c => c.HasAttribute("checked"));
        var enviadasAntes = mediador.Enviados.Count;

        await Atajo(cut, tecla);

        TiposEnfocados(cut).Should().HaveCount(1, "el foco no se mueve ni desaparece");
        cut.FindAll("tbody input[type=checkbox]").Count(c => c.HasAttribute("checked")).Should().Be(marcadasAntes);
        mediador.Enviados.Count.Should().Be(enviadasAntes, "no se envia ningun cambio de configuracion");
    }
}
