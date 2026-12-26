using System.Reflection;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Centros;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Subcontratas.Commands.CambiarNivelServicioSubcontrata;
using CaeManager.Application.Subcontratas.Commands.EditarSubcontrata;
using CaeManager.Application.Subcontratas.Commands.EliminarVerificacionExterna;
using CaeManager.Application.Subcontratas.Commands.GuardarCredencialAccesoSubcontrata;
using CaeManager.Application.Subcontratas.Commands.RegistrarVerificacionExterna;
using CaeManager.Application.Subcontratas.Queries.ObtenerCentrosConActividadDeSubcontrata;
using CaeManager.Application.Subcontratas.Queries.ObtenerCredencialAccesoSubcontrata;
using CaeManager.Application.Subcontratas.Queries.ObtenerCredencialAccesoSubcontrataSinContrasena;
using CaeManager.Application.Subcontratas;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontrataPorId;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontratas;
using CaeManager.Application.Subcontratas.Queries.ObtenerSupervisionSubcontrata;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Subcontratas;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Subcontratas.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Subcontrata 360 (<see cref="SubcontrataWorkspacePanel"/>) contra su mockup
/// Gen 2 («Subcontrata 360 TALVEG.dc.html»). Prueban efectos: qué se ve, qué
/// consultas y comandos salen y con qué parámetros, qué le pasa a la pila del
/// Context Workspace. bUnit no evalúa CSS, así que ninguno afirma un estilo.
///
/// <para>
/// Las esperas se retienen con <see cref="TaskCompletionSource{TResult}"/>
/// SIN continuaciones asíncronas: al liberar dentro de <c>cut.InvokeAsync</c>,
/// la continuación del panel corre en línea en el dispatcher del renderer, y
/// al volver del <c>await</c> ya ha escrito (o descartado) lo que iba a
/// escribir. Sin eso, una comprobación negativa podría pasar solo por llegar
/// antes que la respuesta.
/// </para>
/// </summary>
public partial class Subcontrata360Gen2Tests : BunitContext
{
    /// <summary>BotonCopiar importa ./js/clipboard.js.</summary>
    public Subcontrata360Gen2Tests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        // Los textos de Subcontratas salen de IStringLocalizer<TextosSubcontratas>.
        Services.AddLocalization();
        // Los disparadores de escritura van en SoloConEscritura (AuthorizeView): por
        // defecto un rol que escribe; los tests de Consulta lo sustituyen.
        this.ConRolDeEscritura();
    }

    /// <summary>
    /// Responde según los parámetros de cada consulta —el Id de la
    /// subcontrata, la página pedida—, no por tipo: una consulta con el Id
    /// equivocado recibe lo que le corresponde a ese Id, y el test lo ve.
    /// </summary>
    private sealed class MediatorFalso : IMediator
    {
        public Dictionary<Guid, SubcontrataDetalleDto> Detalles { get; } = [];

        /// <summary>La fila del listado de cada Subcontrata (cumplimiento e incidencias); sin fila, la consulta sale vacía.</summary>
        public Dictionary<Guid, SubcontrataListaDto> Filas { get; } = [];
        public Dictionary<Guid, List<TrabajadorListaDto>> Trabajadores { get; } = [];
        public Dictionary<Guid, List<CentroConActividadDto>> Centros { get; } = [];
        public Dictionary<Guid, SupervisionSubcontrataDto> Supervisiones { get; } = [];
        public Dictionary<Guid, CredencialAccesoSubcontrataDto> Credenciales { get; } = [];
        public List<ClienteSelectorDto> Clientes { get; } = [];
        public List<EmpresaSelectorDto> Empresas { get; } = [];

        /// <summary>Catálogo de tipos de documento por ámbito: la consulta responde según el ámbito que pide.</summary>
        public Dictionary<AmbitoAplicacion, List<TipoDocumentoListaDto>> Tipos { get; } = [];
        public Result ResultadoRegistrarVerificacion { get; set; } = Result.Exito();
        public Result ResultadoEliminarVerificacion { get; set; } = Result.Exito();
        public Result ResultadoEditar { get; set; } = Result.Exito();
        public Result ResultadoGuardarCredenciales { get; set; } = Result.Exito();

        /// <summary>P1-I1: la cuenta no tiene 2FA y Application deniega la credencial con contraseña.</summary>
        public bool SinDobleFactor { get; set; }

        /// <summary>Si devuelve una tarea, la respuesta espera a que se complete.</summary>
        public Func<object, Task?>? Retener { get; set; }

        public ListaSegura<object> Enviadas { get; } = [];

        /// <summary>El token con el que llegó cada petición, en el mismo orden que <see cref="Enviadas"/>.</summary>
        public List<(object Peticion, CancellationToken Token)> Tokens { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            Tokens.Add((request, cancellationToken));
            if (Retener?.Invoke(request) is { } retenida)
                await retenida;
            if (SinDobleFactor && request is ObtenerCredencialAccesoSubcontrataQuery or GuardarCredencialAccesoSubcontrataCommand)
                throw new SegundoFactorRequeridoParaCredencialesException();
            return (TResponse)Responder(request)!;
        }

        private object? Responder(object request) => request switch
        {
            ObtenerSubcontrataPorIdQuery q => Detalles.GetValueOrDefault(q.Id),
            ObtenerSubcontratasQuery q => new ResultadoPaginado<SubcontrataListaDto>(
                q.SubcontrataId is { } idFila && Filas.TryGetValue(idFila, out var fila) ? [fila] : [], 0, q.Pagina, q.TamanoPagina),
            ObtenerTrabajadoresQuery q => Paginar(q),
            ObtenerCentrosConActividadDeSubcontrataQuery q => Centros.GetValueOrDefault(q.SubcontrataId) ?? [],
            ObtenerSupervisionSubcontrataQuery q => Supervisiones.GetValueOrDefault(q.SubcontrataId),
            ObtenerCredencialAccesoSubcontrataQuery q => Credenciales.GetValueOrDefault(q.SubcontrataId),
            ObtenerCredencialAccesoSubcontrataSinContrasenaQuery q => Credenciales.TryGetValue(q.SubcontrataId, out var c)
                ? new CredencialAccesoSubcontrataSinContrasenaDto(c.UrlAcceso, c.CampoEmpresa, c.Usuario, c.Notas)
                : null,
            ObtenerClientesParaSelectorQuery => Clientes,
            ObtenerEmpresasParaSelectorQuery => Empresas,
            ObtenerTiposDocumentoQuery q => q.AmbitoAplicacion is { } ambito
                ? Tipos.GetValueOrDefault(ambito) ?? []
                : Tipos.Values.SelectMany(t => t).ToList(),
            CambiarNivelServicioSubcontrataCommand => Result.Exito(),
            RegistrarVerificacionExternaSubcontrataCommand => ResultadoRegistrarVerificacion,
            EliminarVerificacionExternaSubcontrataCommand => ResultadoEliminarVerificacion,
            EditarSubcontrataCommand => ResultadoEditar,
            GuardarCredencialAccesoSubcontrataCommand => ResultadoGuardarCredenciales,
            _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
        };

        private ResultadoPaginado<TrabajadorListaDto> Paginar(ObtenerTrabajadoresQuery q)
        {
            var todos = q.SubcontrataId is { } id ? Trabajadores.GetValueOrDefault(id) ?? [] : [];
            var pagina = todos.Skip((q.Pagina - 1) * q.TamanoPagina).Take(q.TamanoPagina).ToList();
            return new ResultadoPaginado<TrabajadorListaDto>(pagina, todos.Count, q.Pagina, q.TamanoPagina);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private static SubcontrataDetalleDto Detalle(
        Guid id, string razonSocial, NivelServicioSubcontrata nivel = NivelServicioSubcontrata.Gestionada,
        Guid[]? clientes = null, Guid[]? empresas = null) => new(
        id, razonSocial, "B10380186", new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc),
        clientes ?? [], empresas ?? [], Guid.NewGuid(), nivel, Notas: null, NotaInternaVisible: true);

    private static TrabajadorListaDto Trabajador(string nombre, string apellidos, EstadoDocumento? estado = null) =>
        new(Guid.NewGuid(), nombre, apellidos, "12884021K", "Pinturas Lauburu S.A.", estado);

    private static SupervisionTipoDto Tipo(string nombre, bool exigido, EstadoSupervision estado, DateOnly? verificadoEl = null) =>
        new(Guid.NewGuid(), nombre, exigido, estado,
            verificadoEl is { } fecha
                ? new UltimaVerificacionDto(Guid.NewGuid(), fecha, ResultadoVerificacionExterna.Valido, null, null, false, null)
                : null);

    private static SupervisionCentroDto CentroSupervisado(string nombre, params SupervisionTipoDto[] tipos) =>
        new(Guid.NewGuid(), nombre, "Refrielectric S.A.", tipos);

    private MediatorFalso Registrar(MediatorFalso mediador)
    {
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        return mediador;
    }

    private IRenderedComponent<SubcontrataWorkspacePanel> Renderizar(
        Guid id, string pestana = "informacion", Action<string>? alCambiarPestana = null) =>
        Render<SubcontrataWorkspacePanel>(p => p
            .Add(x => x.EntidadId, id)
            .Add(x => x.PestanaActiva, pestana)
            .Add(x => x.PestanaActivaChanged, EventCallback.Factory.Create<string>(this, v => alCambiarPestana?.Invoke(v))));

    private static IElement Boton(IRenderedComponent<SubcontrataWorkspacePanel> cut, string texto) =>
        cut.FindAll("button").Where(b => b.TextContent.Trim() == texto)
            .Should().ContainSingle($"tiene que haber exactamente un botón «{texto}»").Subject;

    private static string Celda(IRenderedComponent<SubcontrataWorkspacePanel> cut, string rotulo) =>
        cut.FindAll(".celda-info-subcontrata-360")
            .Where(c => c.QuerySelector("span")?.TextContent.Trim() == rotulo)
            .Select(c => c.QuerySelector("strong")?.TextContent.Trim() ?? string.Empty)
            .Should().ContainSingle($"la rejilla tiene que tener exactamente una celda «{rotulo}»").Subject;

    /// <summary>
    /// Demo con IT (2026-11-10): en «Información» un campo opcional sin valor no se pinta (ni «—»): sin CIF no hay celda de
    /// identificación fiscal, y sin Clientes empresariales o Empresas vinculadas no hay celdas de relaciones.
    /// </summary>
    [Fact]
    public void Los_campos_opcionales_sin_valor_no_se_pintan_en_Informacion()
    {
        var id = Guid.NewGuid(); var m = Registrar(new MediatorFalso());
        m.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.") with { Cif = null };

        var cut = Renderizar(id);

        var rotulos = cut.FindAll(".celda-info-subcontrata-360 > span").Select(s => s.TextContent.Trim()).ToList();
        rotulos.Should().NotContain(["Identificación fiscal", "Clientes para los que trabaja", "Empresas a las que presta servicio"]);
        cut.FindAll(".celda-info-subcontrata-360 strong").Select(s => s.TextContent.Trim()).Should().NotContain("—");
        cut.FindAll(".celda-info-subcontrata-360").Should().NotBeEmpty("lo que sí tiene valor sigue saliendo");
    }

    [Fact]
    public void La_identificacion_fiscal_con_valor_sigue_saliendo_en_Informacion()
    {
        var id = Guid.NewGuid(); var m = Registrar(new MediatorFalso());
        m.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");

        var cut = Renderizar(id);

        Celda(cut, "Identificación fiscal").Should().Be("B10380186");
    }

    [Fact]
    public async Task Sin_identificacion_fiscal_muestra_error_y_no_envia()
    {
        var id = Guid.NewGuid(); var m = Registrar(new MediatorFalso());
        m.Detalles[id] = Detalle(id, "Empresa de prueba");
        var cut = Renderizar(id);
        await Boton(cut, "Editar identidad").ClickAsync(new MouseEventArgs());
        var fiscal = cut.FindComponents<CampoTexto>().Single(c => c.Instance.AtributosAdicionales?.ContainsKey("aria-required") == true);
        await cut.InvokeAsync(() => fiscal.Instance.ValorChanged.InvokeAsync(""));
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        cut.Find("input[aria-required='true']").Should().NotBeNull();
        cut.FindAll(".campo-mensaje-error").Should().Contain(e => e.TextContent == "La identificación fiscal es obligatoria.");
        m.Enviadas.OfType<EditarSubcontrataCommand>().Should().BeEmpty();
    }

    /// <summary>
    /// El panel sustituye a la vista previa de la lista (patrón de listados sin menú «⋯»), así
    /// que enseña lo que aquella sacaba de la fila: el cumplimiento, pedido con la consulta del
    /// listado acotada a ESTA Subcontrata.
    /// </summary>
    [Fact]
    public void La_cabecera_ensena_el_cumplimiento_de_la_fila_del_listado_de_esa_subcontrata()
    {
        var id = Guid.NewGuid();
        var otra = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");
        mediador.Filas[id] = Fila(id, cumplimiento: 58);
        mediador.Filas[otra] = Fila(otra, cumplimiento: 91);

        var cut = Renderizar(id);

        cut.Find(".cabecera-subcontrata-360 [data-pieza='anillo']").GetAttribute("aria-label")
            .Should().StartWith("58%", "es el dato de la fila de esta Subcontrata, no el de otra");
        mediador.Enviadas.OfType<ObtenerSubcontratasQuery>().Should().ContainSingle().Which.SubcontrataId.Should().Be(id);
    }

    /// <summary>Sin universo de requisitos (o si la fila no llega) no hay anillo: no se inventa un porcentaje.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sin_cumplimiento_que_ensenar_la_cabecera_no_pinta_anillo(bool filaSinUniverso)
    {
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");
        if (filaSinUniverso)
            mediador.Filas[id] = Fila(id, cumplimiento: null);

        var cut = Renderizar(id);

        cut.Find(".cabecera-subcontrata-360 a.boton-360-pagina").Should().NotBeNull("control positivo: la cabecera está pintada");
        cut.FindAll(".cabecera-subcontrata-360 [data-pieza='anillo']").Should().BeEmpty();
    }

    /// <summary>
    /// «Documentación» lista las incidencias de sus trabajadores que la fila del listado
    /// cuenta en «Vencidos» y «Próximos» —vencidas primero—, como hacía la vista previa.
    /// </summary>
    [Fact]
    public void Documentacion_lista_vencidos_y_proximos_de_sus_trabajadores()
    {
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");
        mediador.Filas[id] = Fila(id, cumplimiento: 58,
            vencidas: [new("Formación PRL — Iñaki Otaegi", EstadoDocumento.Vencido, null, null, null)],
            proximas: [new("Reconocimiento médico — Miguel Sanz", EstadoDocumento.Proximo, null, null, null)]);

        var cut = Renderizar(id, "documentacion");

        cut.FindAll(".fila-incidencia-subcontrata-360").Select(f => f.QuerySelector(".texto-incidencia-subcontrata-360")!.TextContent.Trim())
            .Should().Equal(["Formación PRL — Iñaki Otaegi", "Reconocimiento médico — Miguel Sanz"]);
        Boton(cut, "Ver sus trabajadores").Should().NotBeNull("el camino a sus trabajadores se conserva");
    }

    /// <summary>
    /// Si los vencidos y próximos no se pudieron leer, «Documentación» lo dice: el aviso de
    /// «sin incidencias» se leería como «no hay nada vencido».
    /// </summary>
    [Fact]
    public void Documentacion_dice_que_no_pudo_leer_las_incidencias_en_vez_de_callarlo()
    {
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso
        {
            Retener = p => p is ObtenerSubcontratasQuery ? Task.FromException(new InvalidOperationException("Fallo simulado.")) : null
        });
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");
        mediador.Filas[id] = Fila(id, cumplimiento: 58,
            vencidas: [new("Formación PRL — Iñaki Otaegi", EstadoDocumento.Vencido, null, null, null)]);

        var cut = Renderizar(id, "documentacion");

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No se pudieron leer los documentos vencidos y por vencer de sus trabajadores"));
        cut.Markup.Should().NotContain("tienen documentación propia");
        cut.Markup.Should().NotContain("Los documentos están en cada trabajador");
        cut.Find(".cabecera-subcontrata-360 a.boton-360-pagina").Should().NotBeNull("un fallo de la fila no es un fallo de la ficha");
        Boton(cut, "Ver sus trabajadores").Should().NotBeNull("el camino a sus trabajadores se conserva");
    }

    [Fact]
    public void Documentacion_sin_incidencias_conserva_el_aviso_y_el_camino_a_sus_trabajadores()
    {
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");
        mediador.Filas[id] = Fila(id, cumplimiento: 100);

        var cut = Renderizar(id, "documentacion");

        cut.FindAll(".fila-incidencia-subcontrata-360").Should().BeEmpty();
        Boton(cut, "Ver sus trabajadores").Should().NotBeNull();
    }

    /// <summary>
    /// Tecla «e» del listado: entrar en edición lanza sus propias consultas, y todas las del
    /// panel comparten el DbContext del circuito. Una petición que llega con la cadena de
    /// cargas en vuelo no se atiende en paralelo, sino cuando la cadena termina.
    /// </summary>
    [Fact]
    public async Task Una_peticion_de_edicion_con_la_cadena_de_cargas_en_vuelo_espera_a_que_termine()
    {
        var id = Guid.NewGuid();
        var finDeCadena = new TaskCompletionSource();
        var mediador = Registrar(new MediatorFalso { Retener = p => p is ObtenerSupervisionSubcontrataQuery ? finDeCadena.Task : null });
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");
        var cut = Renderizar(id);
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Should().ContainSingle(
            "control positivo: la cadena está en su última consulta, con la cabecera ya pintada"));
        Boton(cut, "Editar identidad").Should().NotBeNull("control positivo: el panel está en lectura");

        await cut.InvokeAsync(() => workspace.AbrirEnEdicionAsync(EntidadWorkspace.Subcontrata, id, "Pinturas Lauburu S.A."));

        mediador.Enviadas.OfType<ObtenerCredencialAccesoSubcontrataSinContrasenaQuery>().Should().BeEmpty(
            "la cadena sigue en vuelo: no se lanzan consultas en paralelo");

        finDeCadena.SetResult();

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerCredencialAccesoSubcontrataSinContrasenaQuery>().Should().ContainSingle(
            "terminada la cadena, se atiende la petición"));
        cut.WaitForAssertion(() => cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().NotContain("Editar identidad"));
    }

    private static SubcontrataListaDto Fila(
        Guid id, int? cumplimiento,
        IReadOnlyList<IncidenciaSubcontrataDto>? vencidas = null, IReadOnlyList<IncidenciaSubcontrataDto>? proximas = null) => new(
        id, "Pinturas Lauburu S.A.", "B10380186", new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc),
        NivelServicioSubcontrata.Gestionada, cumplimiento, new RecuentosSubcontrataDto(vencidas ?? [], proximas ?? []));

    [Fact]
    public void La_cabecera_dice_quien_es_su_nivel_y_cuantos_centros_quedan_con_un_requisito_exigido_sin_verificar()
    {
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.", NivelServicioSubcontrata.Supervisada);
        mediador.Trabajadores[id] = [Trabajador("Marco", "Vila"), Trabajador("Eider", "Lasa"), Trabajador("Rubén", "Ortiz")];
        mediador.Centros[id] = [new(Guid.NewGuid(), "Centro Norte", "Refrielectric S.A.", 2), new(Guid.NewGuid(), "Planta Zaragoza", "Refrielectric S.A.", 1)];
        mediador.Supervisiones[id] = new SupervisionSubcontrataDto(
        [
            CentroSupervisado("Centro Norte", Tipo("Certificado TGSS", exigido: true, EstadoSupervision.SinVerificar)),
            // Sin verificar, pero el centro NO lo exige: no cuenta.
            CentroSupervisado("Planta Zaragoza",
                Tipo("Seguro RC", exigido: false, EstadoSupervision.SinVerificar),
                Tipo("Certificado TGSS", exigido: true, EstadoSupervision.Vigente, new DateOnly(2026, 8, 11))),
            CentroSupervisado("Centro Sur",
                Tipo("Certificado TGSS", exigido: true, EstadoSupervision.SinVerificar),
                Tipo("Evaluación de riesgos", exigido: true, EstadoSupervision.SinVerificar)),
        ], []);

        var cut = Renderizar(id);

        var cabecera = cut.Find(".cabecera-subcontrata-360");
        cabecera.QuerySelector("h2")!.TextContent.Trim().Should().Be("Pinturas Lauburu S.A.");
        cabecera.TextContent.Should().Contain("Subcontrata").And.NotContain("nivel de subcontratación",
            "ningún DTO trae la profundidad en la cadena, y el mockup la pintaba");
        cabecera.QuerySelectorAll(".badge").Select(b => b.TextContent.Trim()).Should().Equal(
            ["Supervisada", "2 centros sin verificar"],
            "Norte y Sur tienen un requisito exigido sin verificar; Zaragoza solo uno que no se le exige");
        cabecera.TextContent.Should().Contain("3 trabajadores · 2 centros");
    }

    [Fact]
    public void Las_pestanas_con_lista_llevan_su_recuento_total_y_la_lista_dice_cuantos_ensena()
    {
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");
        mediador.Trabajadores[id] = Enumerable.Range(1, 70).Select(i => Trabajador($"Nombre{i:00}", $"Apellido{i:00}")).ToList();
        mediador.Centros[id] = [new(Guid.NewGuid(), "Centro Norte", "Refrielectric S.A.", 2), new(Guid.NewGuid(), "Planta Zaragoza", "Refrielectric S.A.", 1)];
        // Otra subcontrata con trabajadores: si el panel no filtrara por su Id, contaría estos.
        mediador.Trabajadores[Guid.NewGuid()] = [Trabajador("Ajeno", "De otra")];

        var cut = Renderizar(id, "trabajadores");

        var pestanas = cut.FindAll("[role=tab]").Select(t => t.TextContent.Trim()).ToList();
        pestanas.Should().Contain("Trabajadores (70)", "el recuento es el total, no los 50 de la página")
            .And.Contain("Centros (2)").And.Contain("Supervisión").And.Contain("Historial");
        cut.Markup.Should().Contain("Se muestran 50 de 70 trabajadores que puedes ver");
        cut.FindAll(".workspace-fila-entidad").Should().HaveCount(50);
        mediador.Enviadas.OfType<ObtenerTrabajadoresQuery>().Should().ContainSingle()
            .Which.SubcontrataId.Should().Be(id);
    }

    [Fact]
    public async Task Abrir_otra_subcontrata_con_la_carga_de_la_primera_en_vuelo_no_pinta_la_primera()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var respuestaDeA = new TaskCompletionSource();
        var mediador = Registrar(new MediatorFalso
        {
            Retener = p => p is ObtenerSubcontrataPorIdQuery q && q.Id == a ? respuestaDeA.Task : null
        });
        mediador.Detalles[a] = Detalle(a, "Pinturas Lauburu S.A.");
        mediador.Detalles[b] = Detalle(b, "Andamios Deusto S.L.");

        var cut = Renderizar(a);
        cut.FindAll(".cabecera-subcontrata-360").Should().BeEmpty("la cabecera de A sigue en vuelo");

        cut.Render(p => p.Add(x => x.EntidadId, b).Add(x => x.PestanaActiva, "informacion"));
        cut.Find(".cabecera-subcontrata-360 h2").TextContent.Trim().Should().Be("Andamios Deusto S.L.");

        await cut.InvokeAsync(() => respuestaDeA.SetResult());

        cut.Find(".cabecera-subcontrata-360 h2").TextContent.Trim().Should().Be("Andamios Deusto S.L.",
            "la respuesta de A llegó tarde y ya no es la vigente");
        mediador.Enviadas.OfType<ObtenerTrabajadoresQuery>().Select(q => q.SubcontrataId).Should().Equal([b],
            "la cadena de A se corta al llegar: no pide los trabajadores de una ficha que ya no se ve");
    }

    [Fact]
    public async Task Las_credenciales_pedidas_para_la_primera_no_se_ensenan_en_la_segunda()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var credencialDeA = new TaskCompletionSource();
        var mediador = Registrar(new MediatorFalso
        {
            Retener = p => p is ObtenerCredencialAccesoSubcontrataQuery q && q.SubcontrataId == a ? credencialDeA.Task : null
        });
        mediador.Detalles[a] = Detalle(a, "Pinturas Lauburu S.A.");
        mediador.Detalles[b] = Detalle(b, "Andamios Deusto S.L.");
        mediador.Credenciales[a] = new("app.dokify.net/acceso", null, "lauburu.prl", "Lauburu.2026", null);

        var cut = Renderizar(a);
        // Sin await: la consulta de A está retenida.
        var clic = Boton(cut, "Ver credenciales").ClickAsync(new MouseEventArgs());

        cut.Render(p => p.Add(x => x.EntidadId, b).Add(x => x.PestanaActiva, "informacion"));
        await cut.InvokeAsync(() => credencialDeA.SetResult());
        await clic;

        cut.Find(".cabecera-subcontrata-360 h2").TextContent.Trim().Should().Be("Andamios Deusto S.L.");
        cut.Markup.Should().NotContain("lauburu.prl", "son las credenciales de otra subcontrata")
            .And.NotContain("app.dokify.net/acceso");
        Boton(cut, "Ver credenciales");
    }

    /// <summary>
    /// Decisión del propietario (2026-09-23): los secretos del Tenant solo los
    /// leen los roles con escritura. Consulta no ve la tarjeta «Acceso al portal»
    /// ni la edición (que carga las credenciales); el control positivo es el
    /// mismo panel con un rol de gestión.
    /// </summary>
    [Theory]
    [InlineData("Consulta", false)]
    [InlineData("GestorCae", true)]
    public void Las_credenciales_del_portal_y_su_edicion_solo_se_ofrecen_a_los_roles_con_escritura(string rol, bool seOfrecen)
    {
        this.ConRolDeEscritura(rol);
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");

        var cut = Renderizar(id);
        var botones = cut.FindAll("button").Select(b => b.TextContent.Trim()).ToList();

        if (seOfrecen)
        {
            botones.Should().Contain(["Ver credenciales", "Editar identidad"]);
            cut.FindAll("section[aria-label='Acceso al portal']").Should().ContainSingle();
        }
        else
        {
            botones.Should().NotContain(["Ver credenciales", "Editar identidad"]);
            cut.FindAll("section[aria-label='Acceso al portal']").Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Las_credenciales_no_se_piden_al_abrir_y_la_contrasena_sale_enmascarada_hasta_revelarla()
    {
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");
        mediador.Credenciales[id] = new("app.dokify.net/acceso", null, "lauburu.prl", "Lauburu.2026", null);

        var cut = Renderizar(id);

        mediador.Enviadas.OfType<ObtenerCredencialAccesoSubcontrataQuery>().Should().BeEmpty(
            "la consulta devuelve la contraseña: solo viaja tras una acción explícita (DEC-53/DEC-62)");

        await Boton(cut, "Ver credenciales").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<ObtenerCredencialAccesoSubcontrataQuery>().Select(q => q.SubcontrataId).Should().Equal([id]);
        cut.Markup.Should().Contain("lauburu.prl").And.Contain("app.dokify.net/acceso")
            .And.NotContain("Lauburu.2026", "la contraseña llega enmascarada");

        await Boton(cut, "Revelar").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().Contain("Lauburu.2026");
        Boton(cut, "Ocultar").GetAttribute("aria-pressed").Should().Be("true");
        cut.Markup.Should().NotContain("Queda registrado en Auditoría",
            "revelarla no escribe ningún registro de auditoría, y el mockup lo prometía");

        await Boton(cut, "Ocultar credenciales").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().NotContain("lauburu.prl").And.NotContain("Lauburu.2026");
    }

    /// <summary>
    /// P1-I1 (hallazgo de Codex en #900): con la credencial ya cargada, un 2FA
    /// restablecido después no puede dejar revelar ni copiar la contraseña que
    /// quedó en el circuito. Revelar y copiar vuelven a pedirla; sin 2FA la
    /// credencial se suelta de la memoria y la pantalla lleva a configurarlo.
    /// </summary>
    [Theory]
    [InlineData("revelar")]
    [InlineData("copiar")]
    public async Task Con_la_credencial_ya_cargada_y_el_2FA_restablecido_revelar_o_copiar_no_da_la_contrasena(string accion)
    {
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");
        mediador.Credenciales[id] = new("app.dokify.net/acceso", null, "lauburu.prl", "Lauburu.2026", null);
        var modulo = JSInterop.SetupModule("./js/clipboard.js");
        modulo.SetupVoid("copiarAlPortapapeles", _ => true).SetVoidResult();
        var cut = Renderizar(id);
        await Boton(cut, "Ver credenciales").ClickAsync(new MouseEventArgs());
        cut.Markup.Should().Contain("lauburu.prl", "control positivo: con 2FA la credencial se carga");

        mediador.SinDobleFactor = true;
        if (accion == "revelar")
            await Boton(cut, "Revelar").ClickAsync(new MouseEventArgs());
        else
            await cut.Find(".contrasena-subcontrata-360").ParentElement!.QuerySelector(".boton-copiar")!
                .ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<ObtenerCredencialAccesoSubcontrataQuery>().Should().HaveCount(2,
            "revelar y copiar vuelven a pedir la credencial en vez de usar la cargada");
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith("/cuenta/configurar-2fa?motivo=credenciales&returnUrl=%2F",
            "vuelve a la ruta en la que estaba el panel (en bUnit, la raíz)");
        cut.Markup.Should().NotContain("Lauburu.2026").And.NotContain("lauburu.prl",
            "sin 2FA la credencial cargada se suelta del circuito");
        modulo.Invocations.Should().BeEmpty("sin 2FA no hay nada que copiar");
    }

    /// <summary>
    /// Segunda pasada de Codex en #900: copiar la contraseña consulta en el
    /// momento, así que la respuesta puede llegar con otra Subcontrata ya
    /// abierta. Ni se copia la contraseña de la anterior ni, sin 2FA, se toca
    /// el estado de la nueva ni se navega.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Copiar_la_contrasena_de_la_primera_con_la_segunda_ya_abierta_no_copia_ni_toca_la_segunda(bool sinDobleFactor)
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[a] = Detalle(a, "Pinturas Lauburu S.A.");
        mediador.Detalles[b] = Detalle(b, "Andamios Deusto S.L.");
        mediador.Credenciales[a] = new("app.dokify.net/acceso", null, "lauburu.prl", "Lauburu.2026", null);
        mediador.Credenciales[b] = new("app.twind.io", null, "deusto.prl", "Deusto.2026", null);
        var modulo = JSInterop.SetupModule("./js/clipboard.js");
        modulo.SetupVoid("copiarAlPortapapeles", _ => true).SetVoidResult();
        var cut = Renderizar(a);
        await Boton(cut, "Ver credenciales").ClickAsync(new MouseEventArgs());

        var copiaDeA = new TaskCompletionSource();
        mediador.Retener = q => q is ObtenerCredencialAccesoSubcontrataQuery c && c.SubcontrataId == a ? copiaDeA.Task : null;
        mediador.SinDobleFactor = sinDobleFactor;
        // Sin await: la consulta de la copia de A está retenida.
        var clic = cut.Find(".contrasena-subcontrata-360").ParentElement!.QuerySelector(".boton-copiar")!
            .ClickAsync(new MouseEventArgs());

        cut.Render(p => p.Add(x => x.EntidadId, b).Add(x => x.PestanaActiva, "informacion"));
        mediador.SinDobleFactor = false;
        mediador.Retener = null;
        await Boton(cut, "Ver credenciales").ClickAsync(new MouseEventArgs());
        cut.Markup.Should().Contain("deusto.prl", "control positivo: la segunda tiene su credencial abierta");

        mediador.SinDobleFactor = sinDobleFactor;
        await cut.InvokeAsync(() => copiaDeA.SetResult());
        await clic;

        modulo.Invocations.Should().BeEmpty("la contraseña pedida era la de otra subcontrata");
        cut.Markup.Should().Contain("deusto.prl", "la respuesta tardía no suelta la credencial de la segunda");
        Services.GetRequiredService<NavigationManager>().Uri.Should().NotContain("configurar-2fa");
    }

    /// <summary>
    /// P41b (decisión del propietario, 2026-09-19): «Dar de baja» de la
    /// subcontrata solo vive en la lista. La ficha no la ofrece —ni botón, ni
    /// diálogo— y el doble de mediador ya no responde a
    /// <c>EliminarSubcontrataCommand</c>.
    /// </summary>
    [Fact]
    public void La_ficha_no_ofrece_dar_de_baja_a_la_subcontrata()
    {
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");

        var cut = Renderizar(id);

        cut.FindAll("button").Should().NotContain(b => b.TextContent.Contains("Dar de baja", StringComparison.Ordinal));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.Markup.Should().Contain("Pinturas Lauburu S.A.", "control positivo: el panel se pintó, no está vacío");
    }

    /// <summary>
    /// «Cambiar a …» no pasa por DialogoConfirmacion (es reversible), así que
    /// la única guarda contra el doble clic es la del propio panel.
    /// </summary>
    [Fact]
    public async Task Un_doble_clic_en_cambiar_el_nivel_de_servicio_manda_un_solo_comando()
    {
        var id = Guid.NewGuid();
        var comando = new TaskCompletionSource();
        var mediador = Registrar(new MediatorFalso
        {
            Retener = p => p is CambiarNivelServicioSubcontrataCommand ? comando.Task : null
        });
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");

        var cut = Renderizar(id);
        // Sin await: el comando está retenido.
        var primero = Boton(cut, "Cambiar a Supervisada").ClickAsync(new MouseEventArgs());
        var segundo = cut.FindAll("button").Single(b => b.TextContent.Contains("Cambiar a Supervisada")).ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<CambiarNivelServicioSubcontrataCommand>().Should().ContainSingle()
            .Which.NivelServicio.Should().Be(NivelServicioSubcontrata.Supervisada);

        await cut.InvokeAsync(() => comando.SetResult());
        await primero;
        await segundo;

        mediador.Enviadas.OfType<CambiarNivelServicioSubcontrataCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task Retirar_el_panel_con_la_carga_en_vuelo_corta_la_cadena_de_consultas()
    {
        var id = Guid.NewGuid();
        var cabecera = new TaskCompletionSource();
        var mediador = Registrar(new MediatorFalso
        {
            Retener = p => p is ObtenerSubcontrataPorIdQuery ? cabecera.Task : null
        });
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");

        var cut = Renderizar(id);
        var instancia = cut.Instance;
        var campoGeneracion = typeof(SubcontrataWorkspacePanel).GetField("_generacion", BindingFlags.Instance | BindingFlags.NonPublic);
        campoGeneracion.Should().NotBeNull("el test lee la generación para comprobar que Dispose se ejecutó");
        var generacionAntes = (int)campoGeneracion!.GetValue(instancia)!;

        await CierreDePagina.CerrarPaginaAsync(cut, this);

        ((int)campoGeneracion.GetValue(instancia)!).Should().BeGreaterThan(generacionAntes,
            "DisposeComponentsAsync tiene que haber llamado a Dispose del panel (cut.Dispose de bUnit 2.x no lo hace)");

        await InvokeAsync(() => cabecera.SetResult());

        mediador.Enviadas.OfType<ObtenerTrabajadoresQuery>().Should().BeEmpty(
            "retirado el panel, la cabecera que llega tarde no sigue pidiendo datos de una ficha que ya no se ve");
        mediador.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Should().BeEmpty();
    }

    private Task InvokeAsync(Action accion) => Renderer.Dispatcher.InvokeAsync(accion);

    [Fact]
    public async Task Un_trabajador_de_la_lista_lleva_su_estado_documental_y_apila_su_Trabajador_360()
    {
        var id = Guid.NewGuid();
        var vencido = Trabajador("Rubén", "Ortiz", EstadoDocumento.Vencido);
        var sinDocumentos = Trabajador("Nerea", "Aguirre");
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");
        mediador.Trabajadores[id] = [vencido, sinDocumentos];
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        await workspace.AbrirAsync(EntidadWorkspace.Subcontrata, id, "Pinturas Lauburu S.A.", "trabajadores");

        var cut = Renderizar(id, "trabajadores");

        var filas = cut.FindAll(".workspace-fila-entidad").ToList();
        filas.Select(f => f.QuerySelector(".badge")?.TextContent.Trim()).Should().Equal(["Vencido", "Sin documentos"],
            "cada fila dice su estado documental, también la que no tiene ningún documento");

        await filas[0].ClickAsync(new MouseEventArgs());

        workspace.Pila.Should().HaveCount(2, "el Trabajador 360 se apila sobre la subcontrata, no la sustituye");
        workspace.FrameActual!.Tipo.Should().Be(EntidadWorkspace.Trabajador);
        workspace.FrameActual.EntidadId.Should().Be(vencido.Id);
    }

    [Theory]
    [InlineData(NivelServicioSubcontrata.Supervisada, "Los documentos están en cada trabajador", "tienen documentación propia")]
    [InlineData(NivelServicioSubcontrata.Gestionada, "La subcontrata y sus trabajadores tienen documentación propia", "Los documentos están en cada trabajador")]
    public async Task La_pestana_de_documentacion_vacia_dice_donde_mirar_segun_el_nivel_y_lleva_a_sus_trabajadores(
        NivelServicioSubcontrata nivel, string dice, string noDice)
    {
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.", nivel);
        string? pedida = null;

        var cut = Renderizar(id, "documentacion", v => pedida = v);
        cut.Markup.Should().Contain(dice).And.NotContain(noDice);

        await Boton(cut, "Ver sus trabajadores").ClickAsync(new MouseEventArgs());

        pedida.Should().Be("trabajadores");
    }

    [Fact]
    public void Informacion_nombra_sus_relaciones_y_cuenta_las_que_no_puede_nombrar()
    {
        var id = Guid.NewGuid();
        var refrielectric = Guid.NewGuid();
        var clienteSinNombre = Guid.NewGuid();
        var montajes = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.", clientes: [refrielectric, clienteSinNombre], empresas: [montajes]) with
        {
            NombresEmpresasPropias = new Dictionary<Guid, string> { [montajes] = "Montajes Ebro S.L." }
        };
        mediador.Clientes.Add(new(refrielectric, "Refrielectric S.A."));

        var cut = Renderizar(id);

        Celda(cut, "Clientes para los que trabaja").Should().Be("Refrielectric S.A. y 1 más",
            "un Id cuyo nombre no llega se cuenta, no se omite ni se inventa");
        Celda(cut, "Empresas a las que presta servicio").Should().Be("Montajes Ebro S.L.");
        Celda(cut, "Identificación fiscal").Should().Be("B10380186");
    }

    [Fact]
    public void Un_deep_link_a_supervision_abre_esa_pestana_con_la_fecha_de_la_ultima_verificacion()
    {
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");
        mediador.Supervisiones[id] = new SupervisionSubcontrataDto(
        [
            CentroSupervisado("Centro Norte", Tipo("Certificado TGSS", exigido: true, EstadoSupervision.Vigente, new DateOnly(2026, 7, 13))),
            CentroSupervisado("Planta Zaragoza", Tipo("Certificado TGSS", exigido: true, EstadoSupervision.Vigente, new DateOnly(2026, 8, 11))),
        ], []);

        var cut = Renderizar(id, "supervision");

        cut.Find("[role=tab][aria-selected='true']").TextContent.Trim().Should().Be("Supervisión");
        cut.Find(".pestanas-panel").TextContent.Should()
            .Contain("Última verificación registrada el 11/08/2026", "es la más reciente de todos los centros")
            .And.Contain("Centro Norte").And.Contain("Planta Zaragoza");
    }

    // ------------------------------------------------ flujos conservados: utilidades

    private static TipoDocumentoListaDto TipoCatalogo(string nombre, AmbitoAplicacion ambito, int orden) => new(
        Guid.NewGuid(), nombre, null, false, orden, ambito, default, default,
        null, null, null, null, false, false, false, default, []);

    private static SupervisionTipoDto TipoVerificado(string nombre, Guid verificacionId, DateOnly fecha) =>
        new(Guid.NewGuid(), nombre, true, EstadoSupervision.Vigente,
            new UltimaVerificacionDto(verificacionId, fecha, ResultadoVerificacionExterna.Valido, null, null, false, null));

    /// <summary>CampoTexto, CampoSelect y CampoTextarea enlazan su &lt;label for&gt;: se localiza el control por la etiqueta que ve el usuario.</summary>
    private static IElement Control(IRenderedComponent<SubcontrataWorkspacePanel> cut, string etiqueta)
    {
        var id = cut.FindAll("label").Where(l => l.TextContent.Trim() == etiqueta)
            .Should().ContainSingle($"tiene que haber exactamente un campo «{etiqueta}»").Subject.GetAttribute("for");
        return cut.Find($"#{id}");
    }

    private static IElement Casilla(IRenderedComponent<SubcontrataWorkspacePanel> cut, string nombre) =>
        cut.FindAll("label.campo-checkbox").Where(l => l.TextContent.Trim() == nombre)
            .Should().ContainSingle($"tiene que haber exactamente una casilla «{nombre}»").Subject
            .QuerySelector("input[type=checkbox]")!;

    private static IElement BotonDelPie(IRenderedComponent<SubcontrataWorkspacePanel> cut, string selectorPie, string texto) =>
        cut.Find(selectorPie).QuerySelectorAll("button").Where(b => b.TextContent.Trim() == texto)
            .Should().ContainSingle($"el pie tiene que tener exactamente un botón «{texto}»").Subject;

    private static IElement ConfirmarEliminacion(IRenderedComponent<SubcontrataWorkspacePanel> cut) =>
        BotonDelPie(cut, "[role=dialog] .modal-pie", "Eliminar");

    private static IElement BotonEliminarVerificacion(IRenderedComponent<SubcontrataWorkspacePanel> cut, string tipo, string centro) =>
        cut.Find($"button[aria-label='Eliminar la verificación de {tipo} en {centro}']");

    private IReadOnlyList<ToastMensaje> Toasts => Services.GetRequiredService<ToastService>().Mensajes;

    private sealed record EscenaRegistro(Guid Id, Guid Norte, Guid Zaragoza, TipoDocumentoListaDto Seguro, MediatorFalso Mediador);

    /// <summary>
    /// Dos centros seleccionables —con uno solo el panel lo preselecciona y
    /// el test no distinguiría el elegido del primero— y dos tipos en el
    /// catálogo, repartidos entre los dos ámbitos que pide el panel.
    /// </summary>
    private EscenaRegistro PrepararRegistro(MediatorFalso mediador)
    {
        var id = Guid.NewGuid();
        var norte = Guid.NewGuid();
        var zaragoza = Guid.NewGuid();
        var seguro = TipoCatalogo("Seguro RC", AmbitoAplicacion.Empresa, 2);
        Registrar(mediador);
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.", NivelServicioSubcontrata.Supervisada);
        mediador.Tipos[AmbitoAplicacion.Trabajador] = [TipoCatalogo("Certificado TGSS", AmbitoAplicacion.Trabajador, 1)];
        mediador.Tipos[AmbitoAplicacion.Empresa] = [seguro];
        mediador.Supervisiones[id] = new SupervisionSubcontrataDto([],
            [new(norte, "Centro Norte", "Refrielectric S.A."), new(zaragoza, "Planta Zaragoza", "Refrielectric S.A.")]);
        return new(id, norte, zaragoza, seguro, mediador);
    }

    /// <summary>Abre el formulario y elige Planta Zaragoza, «Seguro RC», «No válido», el 03/09/2026 y una captura como evidencia.</summary>
    private async Task<IRenderedComponent<SubcontrataWorkspacePanel>> RellenarRegistroAsync(EscenaRegistro escena)
    {
        var cut = Renderizar(escena.Id, "supervision");
        await Boton(cut, "+ Registrar verificación").ClickAsync(new MouseEventArgs());

        await Control(cut, "Centro").ChangeAsync(new ChangeEventArgs { Value = escena.Zaragoza.ToString() });
        await Control(cut, "Tipo de documento").ChangeAsync(new ChangeEventArgs { Value = escena.Seguro.Id.ToString() });
        await Control(cut, "Resultado").ChangeAsync(new ChangeEventArgs { Value = nameof(ResultadoVerificacionExterna.NoValido) });
        // CampoTexto notifica tras su rebote: InputAsync espera a que termine.
        await Control(cut, "Fecha de verificación").InputAsync(new ChangeEventArgs { Value = "2026-09-03" });
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromBinary([7, 7, 7], "captura-portal.png"));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Adjunto: captura-portal.png"));
        return cut;
    }

    // ------------------------------------------------ registrar una verificación

    [Fact]
    public async Task El_panel_muestra_el_vinculo_pendiente_en_supervision_y_al_elegir_Centro()
    {
        var escena = PrepararRegistro(new MediatorFalso());
        escena.Mediador.Supervisiones[escena.Id] = new SupervisionSubcontrataDto(
            [new SupervisionCentroDto(escena.Norte, "Centro Norte", "Empresa A", [], FaltaVinculoConElCliente: true)],
            [new CentroSeleccionableDto(escena.Zaragoza, "Centro Sur", "Empresa B")]);
        var cut = Renderizar(escena.Id, "supervision");
        const string aviso = "Falta vincular la Subcontrata con el Cliente Empresa A";
        cut.Find(".centro-supervision-subcontrata-360").TextContent.Should().Contain(aviso);

        await Boton(cut, "+ Registrar verificación").ClickAsync(new MouseEventArgs());

        cut.Find(".drawer-panel").TextContent.Should().Contain("Centro Norte").And.Contain(aviso);
        cut.FindComponents<CampoSelect>().Single(c => c.Instance.Etiqueta == "Centro").Instance.Valor.Should().BeEmpty();
        Control(cut, "Centro").QuerySelectorAll("option").Select(o => o.GetAttribute("value"))
            .Should().Equal(string.Empty, escena.Zaragoza.ToString());
    }

    [Fact]
    public async Task Cancelar_verificacion_cierra_sin_cambios_y_pregunta_si_se_edita()
    {
        var escena = PrepararRegistro(new MediatorFalso());
        var cut = Renderizar(escena.Id, "supervision");
        await Boton(cut, "+ Registrar verificación").ClickAsync(new MouseEventArgs());
        await BotonDelPie(cut, ".drawer-pie", "Cancelar").ClickAsync(new MouseEventArgs());
        cut.FindAll(".drawer-panel").Should().BeEmpty();

        await Boton(cut, "+ Registrar verificación").ClickAsync(new MouseEventArgs());
        await Control(cut, "Centro").ChangeAsync(new ChangeEventArgs { Value = escena.Zaragoza.ToString() });
        await BotonDelPie(cut, ".drawer-pie", "Cancelar").ClickAsync(new MouseEventArgs());
        cut.FindAll(".drawer-panel").Should().ContainSingle();
        cut.FindAll("button").Should().Contain(b => b.TextContent.Trim() == "Descartar cambios");
    }

    [Fact]
    public async Task Registrar_una_verificacion_envia_la_subcontrata_el_centro_el_tipo_y_la_evidencia_elegidos_y_refresca_la_supervision()
    {
        var escena = PrepararRegistro(new MediatorFalso());
        var cut = await RellenarRegistroAsync(escena);
        var supervisionesAntes = escena.Mediador.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Count();
        // Lo que devolverá la supervisión al volver a pedirla: si el panel no la refresca, no aparece.
        escena.Mediador.Supervisiones[escena.Id] = new SupervisionSubcontrataDto(
            [CentroSupervisado("Planta Zaragoza", Tipo("Seguro RC", exigido: true, EstadoSupervision.Vigente, new DateOnly(2026, 9, 3)))],
            [new(escena.Norte, "Centro Norte", "Refrielectric S.A."), new(escena.Zaragoza, "Planta Zaragoza", "Refrielectric S.A.")]);

        await BotonDelPie(cut, ".drawer-pie", "Registrar").ClickAsync(new MouseEventArgs());

        var comando = escena.Mediador.Enviadas.OfType<RegistrarVerificacionExternaSubcontrataCommand>().Should().ContainSingle().Subject;
        comando.SubcontrataId.Should().Be(escena.Id);
        comando.CentroId.Should().Be(escena.Zaragoza, "se eligió Planta Zaragoza, no el primer centro de la lista");
        comando.TipoDocumentoId.Should().Be(escena.Seguro.Id);
        comando.Resultado.Should().Be(ResultadoVerificacionExterna.NoValido);
        comando.FechaVerificacion.Should().Be(new DateOnly(2026, 9, 3));
        comando.EvidenciaContenido.Should().Equal([7, 7, 7]);
        comando.EvidenciaNombreArchivo.Should().Be("captura-portal.png");

        escena.Mediador.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Should().HaveCount(supervisionesAntes + 1)
            .And.Subject.Last().SubcontrataId.Should().Be(escena.Id);
        cut.FindAll(".drawer-panel").Should().BeEmpty("registrada, el formulario se cierra");
        cut.Find(".pestanas-panel").TextContent.Should().Contain("Última verificación registrada el 03/09/2026");
        Toasts.Should().ContainSingle(m => m.Mensaje == "Verificación registrada." && m.Tono == TonoToast.Exito);
    }

    // Rediseño fail-closed (ronda 3 de Codex): una fecha a medias llega como null en la misma pulsación; Registrar sin haber salido
    // del campo no puede enviar el Command con null (una verificación sin fecha) ni con la fecha anterior a la edición.
    [Theory]
    [InlineData("Fecha de verificación")]
    [InlineData("Válido hasta (según la plataforma, opcional)")]
    public async Task Registrar_con_una_fecha_a_medias_sin_salir_del_campo_no_envia_el_comando(string etiqueta)
    {
        var escena = PrepararRegistro(new MediatorFalso());
        var cut = await RellenarRegistroAsync(escena);
        await Control(cut, "Válido hasta (según la plataforma, opcional)").InputAsync(new ChangeEventArgs { Value = "2027-09-03" });
        await Control(cut, etiqueta).InputAsync(new ChangeEventArgs { Value = "03/09/202" });

        await BotonDelPie(cut, ".drawer-pie", "Registrar").ClickAsync(new MouseEventArgs());

        escena.Mediador.Enviadas.OfType<RegistrarVerificacionExternaSubcontrataCommand>().Should().BeEmpty(
            "ni con null ni con la fecha válida anterior a la edición");
        cut.FindAll(".drawer-panel").Should().ContainSingle("el formulario sigue abierto para corregir la fecha");
        Toasts.Should().NotContain(m => m.Tono == TonoToast.Exito);
        // Lo bloquea la marca, no solo la lectura de la fecha (ronda 4 de Codex): la fecha de verificación es obligatoria y su
        // TryParse ya rechazaría el null con «indica la fecha»; el aviso de la marca es otro, y es el que sale en los dos casos.
        cut.FindAll(".drawer-panel [role=alert]").Should().Contain(a => a.TextContent.Contains("no es válida"),
            "el formulario dice que hay una fecha que corregir, no que falta");
    }

    [Fact]
    public async Task Al_actualizar_los_Centros_el_panel_conserva_los_datos_y_la_evidencia_para_el_reintento()
    {
        var escena = PrepararRegistro(new MediatorFalso
        {
            ResultadoRegistrarVerificacion = Result.Fallo(Error.Crear("VerificacionExterna.CentroNoEncontrado", "No encontramos este centro."))
        });
        var cut = await RellenarRegistroAsync(escena);
        escena.Mediador.Supervisiones[escena.Id] = new SupervisionSubcontrataDto(
            [new SupervisionCentroDto(escena.Zaragoza, "Centro Sur", "Empresa A", [], FaltaVinculoConElCliente: true)],
            [new CentroSeleccionableDto(escena.Norte, "Centro Norte", "Empresa B")]);

        await BotonDelPie(cut, ".drawer-pie", "Registrar").ClickAsync(new MouseEventArgs());

        cut.Find(".drawer-panel").TextContent.Should().Contain("Falta vincular la Subcontrata con el Cliente Empresa A");
        cut.FindComponents<CampoSelect>().Single(c => c.Instance.Etiqueta == "Centro").Instance.Valor.Should().BeEmpty();
        Control(cut, "Centro").QuerySelectorAll("option").Select(o => o.GetAttribute("value"))
            .Should().Equal(string.Empty, escena.Norte.ToString());
        Toasts.Should().NotContain(m => m.Tono == TonoToast.Exito);

        escena.Mediador.ResultadoRegistrarVerificacion = Result.Exito();
        await Control(cut, "Centro").ChangeAsync(new ChangeEventArgs { Value = escena.Norte.ToString() });
        await BotonDelPie(cut, ".drawer-pie", "Registrar").ClickAsync(new MouseEventArgs());

        var envios = escena.Mediador.Enviadas.OfType<RegistrarVerificacionExternaSubcontrataCommand>().ToList();
        envios.Select(c => c.CentroId).Should().Equal(escena.Zaragoza, escena.Norte);
        envios[1].Should().BeEquivalentTo(envios[0] with { CentroId = escena.Norte });
    }

    [Fact]
    public async Task Si_el_registro_de_la_verificacion_falla_su_motivo_sale_en_el_formulario_que_sigue_abierto_y_se_puede_reintentar()
    {
        const string motivo = "Ese centro ya no está en tu cartera.";
        var escena = PrepararRegistro(new MediatorFalso
        {
            ResultadoRegistrarVerificacion = Result.Fallo(Error.Crear("VerificacionExterna.CentroFueraDeAlcance", motivo))
        });
        var cut = await RellenarRegistroAsync(escena);
        var supervisionesAntes = escena.Mediador.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Count();

        await BotonDelPie(cut, ".drawer-pie", "Registrar").ClickAsync(new MouseEventArgs());

        cut.Find(".drawer-panel [role=alert]").TextContent.Trim().Should().Be(motivo);
        BotonDelPie(cut, ".drawer-pie", "Registrar").HasAttribute("disabled").Should().BeFalse("el guardado terminó: el botón no se queda cargando");
        escena.Mediador.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Should().HaveCount(supervisionesAntes, "nada se registró: no hay qué refrescar");
        Toasts.Should().NotContain(m => m.Tono == TonoToast.Exito);

        escena.Mediador.ResultadoRegistrarVerificacion = Result.Exito();
        await BotonDelPie(cut, ".drawer-pie", "Registrar").ClickAsync(new MouseEventArgs());

        escena.Mediador.Enviadas.OfType<RegistrarVerificacionExternaSubcontrataCommand>().Select(c => (c.CentroId, c.EvidenciaNombreArchivo))
            .Should().Equal([(escena.Zaragoza, "captura-portal.png"), (escena.Zaragoza, "captura-portal.png")],
                "el reintento sale con lo que ya estaba elegido: el fallo no vació el formulario");
        cut.FindAll(".drawer-panel").Should().BeEmpty();
    }

    [Fact]
    public async Task Un_doble_clic_en_Registrar_manda_un_solo_comando()
    {
        var registro = new TaskCompletionSource();
        var escena = PrepararRegistro(new MediatorFalso
        {
            Retener = p => p is RegistrarVerificacionExternaSubcontrataCommand ? registro.Task : null
        });
        var cut = await RellenarRegistroAsync(escena);

        // Sin await: el comando está retenido.
        // El botón se toma una vez: al guardar, el kit lo pinta «Guardando…» y deshabilitado, y el segundo clic llega al mismo botón.
        var registrar = BotonDelPie(cut, ".drawer-pie", "Registrar");
        var primero = registrar.ClickAsync(new MouseEventArgs());
        var segundo = registrar.ClickAsync(new MouseEventArgs());

        escena.Mediador.Enviadas.OfType<RegistrarVerificacionExternaSubcontrataCommand>().Should().ContainSingle();

        await cut.InvokeAsync(() => registro.SetResult());
        await primero;
        await segundo;

        escena.Mediador.Enviadas.OfType<RegistrarVerificacionExternaSubcontrataCommand>().Should().ContainSingle();
    }

    // ------------------------------------------------ eliminar una verificación

    private sealed record EscenaEliminacion(Guid Id, Guid VerificacionNorte, Guid VerificacionZaragoza, MediatorFalso Mediador);

    private EscenaEliminacion PrepararEliminacion(MediatorFalso mediador)
    {
        var id = Guid.NewGuid();
        var norte = Guid.NewGuid();
        var zaragoza = Guid.NewGuid();
        Registrar(mediador);
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.", NivelServicioSubcontrata.Supervisada);
        mediador.Supervisiones[id] = new SupervisionSubcontrataDto(
        [
            CentroSupervisado("Centro Norte", TipoVerificado("Certificado TGSS", norte, new DateOnly(2026, 7, 13))),
            CentroSupervisado("Planta Zaragoza", TipoVerificado("Certificado TGSS", zaragoza, new DateOnly(2026, 8, 11))),
        ], []);
        return new(id, norte, zaragoza, mediador);
    }

    [Fact]
    public void Cada_Eliminar_de_una_verificacion_dice_en_su_nombre_accesible_que_verificacion_y_de_que_centro_borra()
    {
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");
        mediador.Supervisiones[id] = new SupervisionSubcontrataDto(
        [
            CentroSupervisado("Centro Norte",
                TipoVerificado("Certificado TGSS", Guid.NewGuid(), new DateOnly(2026, 7, 13)),
                TipoVerificado("Seguro RC", Guid.NewGuid(), new DateOnly(2026, 7, 20)),
                // Sin verificación: no hay nada que eliminar y no lleva botón.
                Tipo("Evaluación de riesgos", exigido: true, EstadoSupervision.SinVerificar)),
            CentroSupervisado("Planta Zaragoza", TipoVerificado("Certificado TGSS", Guid.NewGuid(), new DateOnly(2026, 8, 11))),
        ], []);

        var cut = Renderizar(id, "supervision");

        cut.FindAll("button").Where(b => b.TextContent.Trim() == "Eliminar").Select(b => b.GetAttribute("aria-label")).Should().Equal(
            [
                "Eliminar la verificación de Certificado TGSS en Centro Norte",
                "Eliminar la verificación de Seguro RC en Centro Norte",
                "Eliminar la verificación de Certificado TGSS en Planta Zaragoza",
            ],
            "tres botones con el mismo texto visible: el nombre accesible es lo único que los distingue, y el tipo se repite entre centros");
    }

    [Fact]
    public void Consulta_ve_la_ficha_y_la_supervision_sin_que_se_le_ofrezca_editar_cambiar_de_nivel_ni_registrar_o_eliminar_verificaciones()
    {
        // Editar, cambiar de nivel, registrar y eliminar verificaciones son ICommand que
        // AutorizacionEscrituraBehavior deniega a Consulta: ofrecerlos era enseñar botones que siempre fallan.
        this.ConRolDeEscritura(Roles.Consulta);
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");
        mediador.Supervisiones[id] = new SupervisionSubcontrataDto(
            [CentroSupervisado("Centro Norte", TipoVerificado("Certificado TGSS", Guid.NewGuid(), new DateOnly(2026, 7, 13)))],
            []);

        var cut = Renderizar(id);

        var enInformacion = cut.FindAll("button").Select(b => b.TextContent.Trim()).ToList();
        enInformacion.Should().NotContain("Editar identidad")
            .And.NotContain(t => t.StartsWith("Cambiar a", StringComparison.Ordinal))
            // Las credenciales de un portal de terceros tampoco (decisión del propietario
            // 2026-09-23, opción A): son la llave para actuar en esa plataforma, no un dato
            // que se mira, y el servidor ya se las devuelve null a Consulta.
            .And.NotContain("Ver credenciales");

        cut.Render(p => p.Add(x => x.EntidadId, id).Add(x => x.PestanaActiva, "supervision"));

        cut.Markup.Should().Contain("Certificado TGSS", "la supervisión es lectura: se ve");
        cut.FindAll("button").Select(b => b.TextContent.Trim())
            .Should().NotContain(["+ Registrar verificación", "Eliminar"]);
    }

    [Fact]
    public async Task Eliminar_una_verificacion_pide_confirmacion_envia_su_id_y_refresca_la_supervision()
    {
        var escena = PrepararEliminacion(new MediatorFalso());
        var cut = Renderizar(escena.Id, "supervision");

        await BotonEliminarVerificacion(cut, "Certificado TGSS", "Planta Zaragoza").ClickAsync(new MouseEventArgs());

        cut.Find("[role=dialog]").TextContent.Should().Contain("¿Eliminar esta verificación?");
        escena.Mediador.Enviadas.OfType<EliminarVerificacionExternaSubcontrataCommand>().Should().BeEmpty("abrir el diálogo no elimina");

        var supervisionesAntes = escena.Mediador.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Count();
        escena.Mediador.Supervisiones[escena.Id] = new SupervisionSubcontrataDto(
            [CentroSupervisado("Centro Norte", TipoVerificado("Certificado TGSS", escena.VerificacionNorte, new DateOnly(2026, 7, 13)))], []);

        await ConfirmarEliminacion(cut).ClickAsync(new MouseEventArgs());

        escena.Mediador.Enviadas.OfType<EliminarVerificacionExternaSubcontrataCommand>().Select(c => c.Id)
            .Should().Equal([escena.VerificacionZaragoza], "es la del botón pulsado, no la de otro centro con el mismo tipo");
        escena.Mediador.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Should().HaveCount(supervisionesAntes + 1);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.Find(".pestanas-panel").TextContent.Should().NotContain("Planta Zaragoza", "la supervisión refrescada ya no la trae");
        Toasts.Should().ContainSingle(m => m.Mensaje == "Verificación eliminada." && m.Tono == TonoToast.Exito);
    }

    [Fact]
    public async Task Si_eliminar_la_verificacion_falla_se_avisa_del_motivo_y_el_dialogo_queda_listo_para_reintentar()
    {
        const string motivo = "La verificación ya no existe.";
        var escena = PrepararEliminacion(new MediatorFalso
        {
            ResultadoEliminarVerificacion = Result.Fallo(Error.Crear("VerificacionExterna.NoEncontrada", motivo))
        });
        var cut = Renderizar(escena.Id, "supervision");
        await BotonEliminarVerificacion(cut, "Certificado TGSS", "Planta Zaragoza").ClickAsync(new MouseEventArgs());
        var supervisionesAntes = escena.Mediador.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Count();

        await ConfirmarEliminacion(cut).ClickAsync(new MouseEventArgs());

        Toasts.Should().ContainSingle(m => m.Mensaje == motivo && m.Tono == TonoToast.Error);
        ConfirmarEliminacion(cut).HasAttribute("disabled").Should().BeFalse("el comando terminó: el botón no se queda cargando");
        escena.Mediador.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Should().HaveCount(supervisionesAntes);

        escena.Mediador.ResultadoEliminarVerificacion = Result.Exito();
        await ConfirmarEliminacion(cut).ClickAsync(new MouseEventArgs());

        escena.Mediador.Enviadas.OfType<EliminarVerificacionExternaSubcontrataCommand>().Select(c => c.Id)
            .Should().Equal([escena.VerificacionZaragoza, escena.VerificacionZaragoza], "el reintento borra la misma verificación");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public async Task Un_doble_clic_en_confirmar_la_eliminacion_manda_un_solo_comando()
    {
        var eliminacion = new TaskCompletionSource();
        var escena = PrepararEliminacion(new MediatorFalso
        {
            Retener = p => p is EliminarVerificacionExternaSubcontrataCommand ? eliminacion.Task : null
        });
        var cut = Renderizar(escena.Id, "supervision");
        await BotonEliminarVerificacion(cut, "Certificado TGSS", "Planta Zaragoza").ClickAsync(new MouseEventArgs());

        // Sin await: el comando está retenido.
        var primero = ConfirmarEliminacion(cut).ClickAsync(new MouseEventArgs());
        var segundo = ConfirmarEliminacion(cut).ClickAsync(new MouseEventArgs());

        escena.Mediador.Enviadas.OfType<EliminarVerificacionExternaSubcontrataCommand>().Should().ContainSingle();

        await cut.InvokeAsync(() => eliminacion.SetResult());
        await primero;
        await segundo;

        escena.Mediador.Enviadas.OfType<EliminarVerificacionExternaSubcontrataCommand>().Should().ContainSingle();
    }

    // ------------------------------------------------ editar identidad y credenciales

    private sealed record EscenaEdicion(SubcontrataDetalleDto Original, Guid Refrielectric, Guid Arrasate, Guid Montajes, MediatorFalso Mediador);

    private EscenaEdicion PrepararEdicion(MediatorFalso mediador)
    {
        var id = Guid.NewGuid();
        var refrielectric = Guid.NewGuid();
        var arrasate = Guid.NewGuid();
        var montajes = Guid.NewGuid();
        Registrar(mediador);
        var original = Detalle(id, "Pinturas Lauburu S.A.", clientes: [refrielectric]);
        mediador.Detalles[id] = original;
        mediador.Clientes.AddRange([new(refrielectric, "Refrielectric S.A."), new(arrasate, "Talleres Arrasate S.Coop.")]);
        mediador.Empresas.Add(new(montajes, "Montajes Ebro S.L."));
        mediador.Credenciales[id] = new("app.dokify.net/acceso", null, "lauburu.prl", null, null);
        return new(original, refrielectric, arrasate, montajes, mediador);
    }

    private async Task<IRenderedComponent<SubcontrataWorkspacePanel>> AbrirEdicionAsync(EscenaEdicion escena)
    {
        var cut = Renderizar(escena.Original.Id);
        await Boton(cut, "Editar identidad").ClickAsync(new MouseEventArgs());
        return cut;
    }

    [Fact]
    public async Task Guardar_la_edicion_envia_los_datos_editados_y_vuelve_a_la_lectura_con_la_cabecera_refrescada()
    {
        var escena = PrepararEdicion(new MediatorFalso());
        var contratanteInicial = Guid.NewGuid();
        escena.Mediador.Empresas.Add(new(contratanteInicial, "Contratante inicial S.L."));
        escena.Mediador.Detalles[escena.Original.Id] = escena.Original with
        {
            ClienteIds = [escena.Refrielectric, Guid.NewGuid()],
            EmpresaIds = [contratanteInicial, Guid.NewGuid()]
        };
        var cut = await AbrirEdicionAsync(escena);

        await Control(cut, "Razón social").InputAsync(new ChangeEventArgs { Value = "Pinturas Lauburu Norte S.A." });
        await Control(cut, "Identificación fiscal *").InputAsync(new ChangeEventArgs { Value = "B12345674" });
        await Casilla(cut, "Refrielectric S.A.").ChangeAsync(new ChangeEventArgs { Value = false });
        await Casilla(cut, "Contratante inicial S.L.").ChangeAsync(new ChangeEventArgs { Value = false });
        await Casilla(cut, "Talleres Arrasate S.Coop.").ChangeAsync(new ChangeEventArgs { Value = true });
        await Casilla(cut, "Montajes Ebro S.L.").ChangeAsync(new ChangeEventArgs { Value = true });
        // Lo que devolverá la cabecera al volver a pedirla.
        escena.Mediador.Detalles[escena.Original.Id] = Detalle(escena.Original.Id, "Pinturas Lauburu Norte S.A.");

        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        var comando = escena.Mediador.Enviadas.OfType<EditarSubcontrataCommand>().Should().ContainSingle().Subject;
        comando.Id.Should().Be(escena.Original.Id);
        comando.RazonSocial.Should().Be("Pinturas Lauburu Norte S.A.");
        comando.Cif.Should().Be("B12345674");
        comando.ClienteIds.Should().BeEquivalentTo([escena.Arrasate]);
        comando.EmpresaIds.Should().BeEquivalentTo([escena.Montajes]);
        comando.ClientesEmpresarialesMostrados.Should().Equal(escena.Refrielectric);
        comando.EmpresasPropiasMostradas.Should().Equal(contratanteInicial);
        comando.Version.Should().Be(escena.Original.Version, "la versión leída es la que protege contra una edición concurrente");

        cut.Find(".cabecera-subcontrata-360 h2").TextContent.Trim().Should().Be("Pinturas Lauburu Norte S.A.");
        cut.FindAll(".rejilla-info-subcontrata-360").Should().ContainSingle("guardado, se vuelve a la lectura");
        Toasts.Should().ContainSingle(m => m.Mensaje == "Subcontrata actualizada correctamente." && m.Tono == TonoToast.Exito);
    }

    [Fact]
    public async Task Al_abrir_la_edicion_se_marcan_y_envian_las_contrapartes_del_detalle_recien_leido()
    {
        var escena = PrepararEdicion(new MediatorFalso());
        var id = escena.Original.Id;
        var cut = Renderizar(id);
        var detalleActual = escena.Original with
        {
            ClienteIds = [escena.Arrasate],
            EmpresaIds = [escena.Montajes],
            Version = Guid.NewGuid()
        };
        escena.Mediador.Detalles[id] = detalleActual;

        await Boton(cut, "Editar identidad").ClickAsync(new MouseEventArgs());

        Casilla(cut, "Talleres Arrasate S.Coop.").HasAttribute("checked").Should().BeTrue();
        Casilla(cut, "Montajes Ebro S.L.").HasAttribute("checked").Should().BeTrue();
        Casilla(cut, "Refrielectric S.A.").HasAttribute("checked").Should().BeFalse();

        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        var comando = escena.Mediador.Enviadas.OfType<EditarSubcontrataCommand>().Should().ContainSingle().Subject;
        comando.ClienteIds.Should().Equal(escena.Arrasate);
        comando.EmpresaIds.Should().Equal(escena.Montajes);
        comando.ClientesEmpresarialesMostrados.Should().Equal(escena.Arrasate);
        comando.EmpresasPropiasMostradas.Should().Equal(escena.Montajes);
        comando.Version.Should().Be(detalleActual.Version);
    }

    [Fact]
    public async Task Si_la_subcontrata_deja_de_ser_visible_el_detalle_anterior_no_abre_la_edicion()
    {
        var escena = PrepararEdicion(new MediatorFalso());
        var id = escena.Original.Id;
        var cut = Renderizar(id);
        escena.Mediador.Detalles.Remove(id);

        await Boton(cut, "Editar identidad").ClickAsync(new MouseEventArgs());

        cut.FindAll(".rejilla-info-subcontrata-360").Should().ContainSingle();
        Toasts.Should().ContainSingle(m => m.Tono == TonoToast.Error);
    }

    [Fact]
    public async Task Si_guardar_la_edicion_falla_su_motivo_sale_en_el_formulario_y_se_sigue_editando_con_lo_escrito()
    {
        const string motivo = "Ya existe otra subcontrata con ese CIF.";
        var escena = PrepararEdicion(new MediatorFalso
        {
            ResultadoEditar = Result.Fallo(Error.Crear("Subcontrata.CifDuplicado", motivo))
        });
        var cut = await AbrirEdicionAsync(escena);
        var lecturasAlAbrir = escena.Mediador.Enviadas.OfType<ObtenerSubcontrataPorIdQuery>().Count();
        await Control(cut, "Razón social").InputAsync(new ChangeEventArgs { Value = "Pinturas Lauburu Norte S.A." });

        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        cut.FindAll(".alerta-formulario[role=alert]").Select(a => a.TextContent.Trim()).Should().Equal([motivo]);
        Boton(cut, "Guardar").HasAttribute("disabled").Should().BeFalse("el guardado terminó: el botón no se queda cargando");
        cut.FindAll(".rejilla-info-subcontrata-360").Should().BeEmpty("un rechazo no saca de la edición");
        escena.Mediador.Enviadas.OfType<ObtenerSubcontrataPorIdQuery>().Should().HaveCount(lecturasAlAbrir,
            "el guardado rechazado no vuelve a pedir el detalle");
        Toasts.Should().NotContain(m => m.Tono == TonoToast.Exito);

        escena.Mediador.ResultadoEditar = Result.Exito();
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        escena.Mediador.Enviadas.OfType<EditarSubcontrataCommand>().Select(c => c.RazonSocial)
            .Should().Equal(["Pinturas Lauburu Norte S.A.", "Pinturas Lauburu Norte S.A."], "el reintento conserva lo escrito");
    }

    [Fact]
    public async Task Un_doble_clic_en_Guardar_la_edicion_manda_un_solo_comando()
    {
        var edicion = new TaskCompletionSource();
        var escena = PrepararEdicion(new MediatorFalso
        {
            Retener = p => p is EditarSubcontrataCommand ? edicion.Task : null
        });
        var cut = await AbrirEdicionAsync(escena);

        // Sin await: el comando está retenido.
        var primero = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        var segundo = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        escena.Mediador.Enviadas.OfType<EditarSubcontrataCommand>().Should().ContainSingle();

        await cut.InvokeAsync(() => edicion.SetResult());
        await primero;
        await segundo;

        escena.Mediador.Enviadas.OfType<EditarSubcontrataCommand>().Should().ContainSingle();
    }

    /// <summary>Lo que se marcara con el guardado en vuelo no iría en él: los campos se deshabilitan hasta que responde.</summary>
    [Fact]
    public async Task Mientras_se_guarda_la_edicion_no_se_cambian_las_relaciones()
    {
        var edicion = new TaskCompletionSource();
        var escena = PrepararEdicion(new MediatorFalso
        {
            ResultadoEditar = Result.Fallo(Error.Crear("Prueba", "No se pudo guardar.")),
            Retener = p => p is EditarSubcontrataCommand ? edicion.Task : null
        });
        var cut = await AbrirEdicionAsync(escena);
        cut.Find("fieldset.campos-edicion-informacion").HasAttribute("disabled").Should().BeFalse();

        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        cut.Find("fieldset.campos-edicion-informacion").HasAttribute("disabled").Should().BeTrue();
        await Casilla(cut, "Talleres Arrasate S.Coop.").ChangeAsync(new ChangeEventArgs { Value = true });
        await Casilla(cut, "Montajes Ebro S.L.").ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.InvokeAsync(() => edicion.SetResult());
        await guardado;

        // El servidor lo rechazó: el formulario sigue abierto, editable y con lo que se envió.
        cut.Find("fieldset.campos-edicion-informacion").HasAttribute("disabled").Should().BeFalse();
        escena.Mediador.Retener = null;
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        var comandos = escena.Mediador.Enviadas.OfType<EditarSubcontrataCommand>().ToList();
        comandos.Should().HaveCount(2);
        comandos[1].ClienteIds.Should().Equal(comandos[0].ClienteIds);
        comandos[1].EmpresaIds.Should().Equal(comandos[0].EmpresaIds);
    }

    /// <summary>Los Centros en los que se puede verificar salen de las relaciones: al guardarlas, se vuelven a pedir.</summary>
    [Fact]
    public async Task Al_guardar_las_relaciones_se_releen_los_Centros_verificables()
    {
        var escena = PrepararEdicion(new MediatorFalso());
        var id = escena.Original.Id;
        escena.Mediador.Supervisiones[id] = new([], [new(Guid.NewGuid(), "Planta Zaragoza", "Refrielectric S.A.")]);
        var cut = await AbrirEdicionAsync(escena);
        await Casilla(cut, "Refrielectric S.A.").ChangeAsync(new ChangeEventArgs { Value = false });
        escena.Mediador.Supervisiones[id] = new([], []);

        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        cut.Render(p => p.Add(x => x.EntidadId, id).Add(x => x.PestanaActiva, "supervision"));

        Boton(cut, "+ Registrar verificación").HasAttribute("disabled").Should().BeTrue("ya no queda ningún Centro en el que verificar");
    }

    /// <summary>
    /// No afirma nada de la contraseña: cómo se precarga en la edición es un
    /// contrato que se decide en otra parte, y este test no debe fijarlo.
    /// </summary>
    [Fact]
    public async Task Guardar_las_credenciales_envia_lo_editado_y_conserva_lo_que_no_se_toco()
    {
        var escena = PrepararEdicion(new MediatorFalso());
        var cut = await AbrirEdicionAsync(escena);

        await Control(cut, "Usuario").InputAsync(new ChangeEventArgs { Value = "lauburu.admin" });
        await Control(cut, "Notas").InputAsync(new ChangeEventArgs { Value = "Portal renovado en septiembre" });

        await Boton(cut, "Guardar credenciales").ClickAsync(new MouseEventArgs());

        var comando = escena.Mediador.Enviadas.OfType<GuardarCredencialAccesoSubcontrataCommand>().Should().ContainSingle().Subject;
        comando.SubcontrataId.Should().Be(escena.Original.Id);
        comando.UrlAcceso.Should().Be("app.dokify.net/acceso", "precargada y sin tocar: se reenvía tal cual");
        comando.CampoEmpresa.Should().BeNull();
        comando.Usuario.Should().Be("lauburu.admin");
        comando.Notas.Should().Be("Portal renovado en septiembre");
        Toasts.Should().ContainSingle(m => m.Mensaje == "Credenciales guardadas correctamente." && m.Tono == TonoToast.Exito);
    }

    /// <summary>
    /// DEFECTO 2 (2026-09-11): el formulario de edición precargaba la
    /// contraseña real vía <c>ObtenerCredencialAccesoSubcontrataQuery</c> —la
    /// consulta marcada como <c>IConsultaDeSecretosDeTenant</c>—, así que
    /// viajaba al circuito y al DOM (enmascarada visualmente, pero presente)
    /// aunque nadie pulsara «Revelar». Ahora abrir la edición usa
    /// <c>ObtenerCredencialAccesoSubcontrataSinContrasenaQuery</c>, cuyo DTO
    /// no tiene esa propiedad: la contraseña solo llega por su camino
    /// explícito, «Ver credenciales»/«Revelar» en la tarjeta de lectura (ver
    /// <see cref="Las_credenciales_no_se_piden_al_abrir_y_la_contrasena_sale_enmascarada_hasta_revelarla"/>)
    /// o «Copiar» en este formulario.
    /// </summary>
    [Fact]
    public async Task Abrir_la_edicion_no_precarga_la_contrasena_y_guardar_sin_tocarla_la_conserva()
    {
        var escena = PrepararEdicion(new MediatorFalso());
        // PrepararEdicion no pone contraseña almacenada: sin una real que
        // pudiera filtrarse, la comprobación de abajo pasaría igual con el
        // defecto sin corregir. Se fija una para que el test sea sensible.
        escena.Mediador.Credenciales[escena.Original.Id] = new("app.dokify.net/acceso", null, "lauburu.prl", "Lauburu.2026", null);
        var cut = await AbrirEdicionAsync(escena);

        escena.Mediador.Enviadas.OfType<ObtenerCredencialAccesoSubcontrataQuery>().Should().BeEmpty(
            "abrir la edición no debe pedir la consulta que descifra la contraseña");
        cut.Markup.Should().NotContain("Lauburu.2026", "la contraseña almacenada no debe llegar nunca al DOM del formulario");
        Control(cut, "Contraseña").GetAttribute("value").Should().BeNullOrEmpty(
            "el campo empieza vacío: la contraseña almacenada nunca llega al formulario");

        await Boton(cut, "Guardar credenciales").ClickAsync(new MouseEventArgs());

        var comando = escena.Mediador.Enviadas.OfType<GuardarCredencialAccesoSubcontrataCommand>().Should().ContainSingle().Subject;
        comando.Contrasena.Should().BeNullOrEmpty(
            "sin tocar el campo, el comando no manda nada — GuardarCredencialAccesoSubcontrataCommandHandler conserva la almacenada (DEC-62)");
    }

    /// <summary>
    /// P1-I2 (hueco de #900): escribir la credencial exige el mismo 2FA que
    /// leerla. Con la edición abierta y el 2FA restablecido después, guardar se
    /// deniega en Application; la pantalla no anuncia el guardado y lleva a
    /// activar el 2FA con la vuelta a la ficha.
    /// </summary>
    [Fact]
    public async Task Sin_2FA_guardar_las_credenciales_no_se_da_por_hecho_y_lleva_a_activarlo_volviendo_a_la_ficha()
    {
        const string ficha = "/subcontratas?ficha=lauburu&pestana=informacion";
        var escena = PrepararEdicion(new MediatorFalso());
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo(ficha);
        var cut = await AbrirEdicionAsync(escena);
        await Control(cut, "Usuario").InputAsync(new ChangeEventArgs { Value = "lauburu.admin" });
        escena.Mediador.SinDobleFactor = true;

        await Boton(cut, "Guardar credenciales").ClickAsync(new MouseEventArgs());

        escena.Mediador.Enviadas.OfType<GuardarCredencialAccesoSubcontrataCommand>().Should().ContainSingle(
            "barrera: el comando se envió y fue la denegación la que respondió");
        navegacion.Uri.Should().Be(navegacion.BaseUri.TrimEnd('/')
            + "/cuenta/configurar-2fa?motivo=credenciales&returnUrl=" + Uri.EscapeDataString(ficha));
        Toasts.Should().NotContain(m => m.Tono == TonoToast.Exito);
        cut.FindAll(".alerta-formulario[role=alert]").Should().BeEmpty("no es un fallo genérico de guardado");
    }

    [Fact]
    public async Task Si_guardar_las_credenciales_falla_su_motivo_sale_junto_a_ellas_y_se_puede_reintentar()
    {
        const string motivo = "La URL de acceso es demasiado larga.";
        var escena = PrepararEdicion(new MediatorFalso
        {
            ResultadoGuardarCredenciales = Result.Fallo(Error.Crear("Credencial.UrlDemasiadoLarga", motivo))
        });
        var cut = await AbrirEdicionAsync(escena);
        await Control(cut, "Usuario").InputAsync(new ChangeEventArgs { Value = "lauburu.admin" });

        await Boton(cut, "Guardar credenciales").ClickAsync(new MouseEventArgs());

        cut.FindAll(".alerta-formulario[role=alert]").Select(a => a.TextContent.Trim()).Should().Equal([motivo]);
        Boton(cut, "Guardar credenciales").HasAttribute("disabled").Should().BeFalse("el guardado terminó: el botón no se queda cargando");
        cut.FindAll(".rejilla-info-subcontrata-360").Should().BeEmpty("un rechazo no saca de la edición");
        Toasts.Should().NotContain(m => m.Tono == TonoToast.Exito);

        escena.Mediador.ResultadoGuardarCredenciales = Result.Exito();
        await Boton(cut, "Guardar credenciales").ClickAsync(new MouseEventArgs());

        escena.Mediador.Enviadas.OfType<GuardarCredencialAccesoSubcontrataCommand>().Select(c => c.Usuario)
            .Should().Equal(["lauburu.admin", "lauburu.admin"], "el reintento conserva lo escrito");
        cut.FindAll(".alerta-formulario[role=alert]").Should().BeEmpty("el reintento que sale bien retira el motivo del fallo anterior");
    }

    [Fact]
    public async Task Un_doble_clic_en_Guardar_credenciales_manda_un_solo_comando()
    {
        var guardado = new TaskCompletionSource();
        var escena = PrepararEdicion(new MediatorFalso
        {
            Retener = p => p is GuardarCredencialAccesoSubcontrataCommand ? guardado.Task : null
        });
        var cut = await AbrirEdicionAsync(escena);

        // Sin await: el comando está retenido.
        var primero = Boton(cut, "Guardar credenciales").ClickAsync(new MouseEventArgs());
        var segundo = Boton(cut, "Guardar credenciales").ClickAsync(new MouseEventArgs());

        escena.Mediador.Enviadas.OfType<GuardarCredencialAccesoSubcontrataCommand>().Should().ContainSingle();

        await cut.InvokeAsync(() => guardado.SetResult());
        await primero;
        await segundo;

        escena.Mediador.Enviadas.OfType<GuardarCredencialAccesoSubcontrataCommand>().Should().ContainSingle();
    }

    // ------------------------------------------------ cancelación al retirar el panel

    /// <summary>
    /// El doble convierte la cancelación del token en la de la consulta
    /// retenida, como haría EF: si el panel no cancela, la tarea se queda
    /// pendiente y el token sin cancelar.
    /// </summary>
    [Fact]
    public async Task Retirar_el_panel_cancela_la_consulta_que_estaba_en_vuelo_sin_dejar_una_excepcion_sin_controlar()
    {
        var id = Guid.NewGuid();
        var trabajadores = new TaskCompletionSource();
        var mediador = Registrar(new MediatorFalso
        {
            Retener = p => p is ObtenerTrabajadoresQuery ? trabajadores.Task : null
        });
        mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.");

        var cut = Renderizar(id);
        var token = mediador.Tokens.Where(t => t.Peticion is ObtenerTrabajadoresQuery)
            .Should().ContainSingle("la cadena está parada en los trabajadores").Subject.Token;
        token.CanBeCanceled.Should().BeTrue("la consulta tiene que llevar el token del panel, no CancellationToken.None");
        token.Register(() => trabajadores.TrySetCanceled(token));

        await CierreDePagina.CerrarPaginaAsync(cut, this);

        token.IsCancellationRequested.Should().BeTrue("Dispose cancela lo que ya estaba emitido");
        trabajadores.Task.IsCanceled.Should().BeTrue();
        Renderer.UnhandledException.IsCompleted.Should().BeFalse("la cancelación la absorbe el catch de la propia carga");
        mediador.Enviadas.OfType<ObtenerCentrosConActividadDeSubcontrataQuery>().Should().BeEmpty("y la cadena no sigue");
    }

    [Fact]
    public async Task Todas_las_consultas_de_carga_llevan_el_token_del_panel_y_ninguna_sobrevive_a_retirarlo()
    {
        var escena = PrepararEdicion(new MediatorFalso());
        var id = escena.Original.Id;
        escena.Mediador.Detalles[id] = Detalle(id, "Pinturas Lauburu S.A.", clientes: [escena.Refrielectric], empresas: [escena.Montajes]);
        escena.Mediador.Supervisiones[id] = new SupervisionSubcontrataDto([], [new(Guid.NewGuid(), "Centro Norte", "Refrielectric S.A.")]);
        escena.Mediador.Tipos[AmbitoAplicacion.Empresa] = [TipoCatalogo("Seguro RC", AmbitoAplicacion.Empresa, 1)];

        var cut = Renderizar(id);
        await Boton(cut, "Ver credenciales").ClickAsync(new MouseEventArgs());
        await Boton(cut, "Editar identidad").ClickAsync(new MouseEventArgs());
        cut.Render(p => p.Add(x => x.EntidadId, id).Add(x => x.PestanaActiva, "supervision"));
        await Boton(cut, "+ Registrar verificación").ClickAsync(new MouseEventArgs());

        var consultas = escena.Mediador.Tokens.Where(t => t.Peticion.GetType().Name.EndsWith("Query", StringComparison.Ordinal)).ToList();
        consultas.Select(t => t.Peticion.GetType().Name).Distinct().Should().BeEquivalentTo(
            [
                nameof(ObtenerSubcontrataPorIdQuery), nameof(ObtenerSubcontratasQuery), nameof(ObtenerClientesParaSelectorQuery),
                nameof(ObtenerEmpresasParaSelectorQuery), nameof(ObtenerTrabajadoresQuery), nameof(ObtenerCentrosConActividadDeSubcontrataQuery), nameof(ObtenerSupervisionSubcontrataQuery),
                nameof(ObtenerCredencialAccesoSubcontrataQuery), nameof(ObtenerCredencialAccesoSubcontrataSinContrasenaQuery), nameof(ObtenerTiposDocumentoQuery),
            ],
            "el recorrido tiene que haber pasado por todas las consultas que lanza el panel, o la comprobación no las mira");
        consultas.Should().OnlyContain(t => t.Token.CanBeCanceled && !t.Token.IsCancellationRequested);

        await CierreDePagina.CerrarPaginaAsync(cut, this);

        consultas.Should().OnlyContain(t => t.Token.IsCancellationRequested, "retirado el panel no queda ninguna consulta suya viva");
    }
}
