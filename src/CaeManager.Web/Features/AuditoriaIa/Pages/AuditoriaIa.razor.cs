using System.Globalization;
using CaeManager.Domain.Common;
using CaeManager.Application.Common;
using CaeManager.Application.DocumentosIa.Queries;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.AuditoriaIa.Recursos;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.AuditoriaIa.Pages;

public partial class AuditoriaIa : CaeManager.Web.Components.PaginaIntegrableConfiguracionBase
{
    /// <summary>
    /// Códigos que el desplegable ofrece, con su nombre legible. Es también la
    /// tabla de traducción del badge de proveedor, que antes imprimía el código
    /// en crudo («mistral-ocr», «ninguno»). Un código que no esté aquí se
    /// muestra tal cual: inventarle un nombre sería peor que enseñarlo.
    /// </summary>
    private static readonly (string Codigo, string Nombre)[] ProveedoresDelDesplegable =
    [
        ("anthropic", "Anthropic"),
        ("gemini", "Gemini"),
        ("mistral-ocr", "Mistral OCR"),
        ("cache", "Caché"),
        ("ninguno", "Sin proveedor (fallo)"),
    ];

    private static readonly CultureInfo Espanol = CultureInfo.GetCultureInfo("es-ES");

    [Inject] private IStringLocalizer<TextosAuditoriaIa> Textos { get; set; } = default!;
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "proveedor")]
    public string? ProveedorInicial { get; set; }

    private ResultadoPaginado<RegistroAuditoriaIaDto>? _resultado;
    private bool _cargando = true;
    private bool _error;
    private string? _filtroProveedor;
    private int _pagina = 1;
    private const int TamanoPagina = 30;

    /// <summary>Registro con el panel de detalle abierto; como mucho uno.</summary>
    private Guid? _registroAbierto;

    /// <summary>
    /// Número de la última carga pedida. Cada <see cref="CargarAsync"/> se
    /// queda con el suyo y, al volver del <c>await</c>, solo escribe estado si
    /// sigue siendo el vigente: una respuesta vieja que llegue la última (se
    /// filtró o se paginó mientras estaba en vuelo) pintaría sus filas bajo el
    /// filtro y la página nuevos.
    /// </summary>
    private int _cargaVigente;

    protected override Task OnInitializedAsync()
    {
        // Ver el comentario equivalente en Auditoria.razor.cs: OnInitializedAsync
        // corre antes que OnParametersSet en el primer render, así que la
        // carga inicial necesita el filtro ya resuelto aquí, no solo allí.
        _filtroProveedor = string.IsNullOrWhiteSpace(ProveedorInicial) ? null : ProveedorInicial;
        return CargarAsync();
    }

    /// <summary>
    /// Re-sincroniza el filtro con la URL en navegaciones posteriores y recarga
    /// solo si esta cambia el filtro mostrado. Así volver atrás o adelante no
    /// conserva filas de la consulta anterior, mientras que los manejadores de
    /// filtro, que ya cargan explícitamente, no generan una segunda consulta.
    /// </summary>
    protected override Task OnParametersSetAsync()
    {
        var filtroDeLaUrl = string.IsNullOrWhiteSpace(ProveedorInicial) ? null : ProveedorInicial;
        if (filtroDeLaUrl == _filtroProveedor)
            return Task.CompletedTask;

        _filtroProveedor = filtroDeLaUrl;
        _pagina = 1;
        return CargarAsync();
    }

    private async Task CargarAsync()
    {
        var carga = ++_cargaVigente;
        _cargando = true;
        _error = false;
        _registroAbierto = null;
        StateHasChanged();

        ResultadoPaginado<RegistroAuditoriaIaDto>? resultado = null;
        var fallo = false;
        try
        {
            resultado = await Mediator.Send(new ObtenerAuditoriaIaQuery(_filtroProveedor, _pagina, TamanoPagina));
        }
        catch (Exception)
        {
            fallo = true;
        }

        // Una carga posterior ya manda: ni sus datos ni su error son de la
        // pantalla que se está viendo, y tampoco puede apagar su «cargando».
        if (carga != _cargaVigente)
            return;

        if (!fallo)
            _resultado = resultado;
        _idEnfocado = null;
        _error = fallo;
        _cargando = false;
    }

    private Task FiltrarPorProveedorAsync(string? proveedor)
    {
        _filtroProveedor = string.IsNullOrWhiteSpace(proveedor) ? null : proveedor;
        _pagina = 1;
        NavigationManager.ActualizarFiltroEnUrl("proveedor", proveedor);
        return CargarAsync();
    }

    /// <summary>
    /// Único filtro de la página. Ver <c>Auditoria.razor.cs</c>: separa "no hay
    /// nada" de "nada con este filtro", que aquí además se leen al revés — un
    /// cero filtrando por fallos es una buena noticia, no una IA parada.
    /// </summary>
    private bool HayFiltrosActivos => !string.IsNullOrWhiteSpace(_filtroProveedor);

    /// <summary>Ver el comentario de <c>Auditoria.razor.cs</c>: la condición se
    /// aplana en una propiedad para que la guarda quede en el idioma que el
    /// trinquete de vacío-por-filtro sabe leer.</summary>
    private bool SinRegistros => _resultado is null || _resultado.Elementos.Count == 0;

    /// <summary>
    /// La página ya cargada. Solo se usa en la rama que <see cref="SinRegistros"/>
    /// descarta, donde nunca es null — pero el compilador no puede verlo a
    /// través de una propiedad, y CI compila con <c>-warnaserror</c>.
    /// </summary>
    private ResultadoPaginado<RegistroAuditoriaIaDto> Resultado => _resultado!;

    private bool FiltroFueraDelDesplegable =>
        HayFiltrosActivos && _filtroProveedor != AuditoriaExtraccionIa.ProveedorReserva && ProveedoresDelDesplegable.All(p => p.Codigo != _filtroProveedor);

    private Task LimpiarFiltrosAsync() => FiltrarPorProveedorAsync(null);

    private Task IrAPaginaAsync(int pagina)
    {
        _pagina = pagina;
        return CargarAsync();
    }

    private void AlternarDetalle(Guid registroId) =>
        _registroAbierto = _registroAbierto == registroId ? null : registroId;

    /// <summary>
    /// El tipo de documento que se esperaba leer. Cuando el sistema no tenía tipo, el registro guarda la instrucción
    /// interna que se mandó al proveedor: se enseña «Sin tipo indicado» y no esa instrucción.
    /// </summary>
    private string TipoEsperadoVisible(string tipoEsperado) =>
        TipoEsperadoAuditoriaIa.EsInstruccionInterna(tipoEsperado) ? Textos["TipoEsperadoSinIndicar"].Value : tipoEsperado;

    private string NombreProveedor(string proveedorCodigo) =>
        proveedorCodigo == AuditoriaExtraccionIa.ProveedorReserva ? Textos["LecturaSinTerminar"].Value :
        ProveedoresDelDesplegable.FirstOrDefault(p => p.Codigo == proveedorCodigo).Nombre ?? proveedorCodigo;

    /// <summary>
    /// <see cref="RegistroAuditoriaIaDto.ProveedoresInvocados"/> es una lista de
    /// códigos separados por coma, en el orden en que se probaron para la
    /// estructuración. Se traducen a nombre legible y se unen con «→» para no
    /// perder ese orden — es justo lo que distingue "se llamó a Gemini porque
    /// Anthropic falló" de "se llamó a Anthropic porque Gemini falló".
    /// </summary>
    private string FormatearProveedoresInvocados(string? proveedoresInvocados) =>
        string.IsNullOrWhiteSpace(proveedoresInvocados)
            ? "—"
            : string.Join(" → ", proveedoresInvocados.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(NombreProveedor));

    private static TonoBadge BadgeParaProveedor(string proveedorCodigo) => proveedorCodigo switch
    {
        "cache" => TonoBadge.Info,
        "ninguno" => TonoBadge.Peligro,
        "reserva" => TonoBadge.Advertencia,
        _ => TonoBadge.Exito
    };

    private static TonoBadge BadgeParaConfianza(int confianza) => confianza switch
    {
        >= 80 => TonoBadge.Exito,
        >= 60 => TonoBadge.Advertencia,
        _ => TonoBadge.Peligro
    };

    private static string FormatearFecha(DateTime utc) => utc.EnHoraPeninsular().ToString("dd/MM/yyyy HH:mm");

    private static string FormatearCoste(decimal? coste) =>
        coste.HasValue ? $"{coste.Value:F4} USD" : "—";

    /// <summary>Con separador de miles («12.040»): la columna se lee alineada a la derecha.</summary>
    private static string FormatearMilisegundos(long milisegundos) => milisegundos.ToString("N0", Espanol);

    /// <summary>
    /// La huella completa son 64 caracteres hexadecimales y rompería el panel;
    /// se abrevia a la vista y se copia entera con el botón (y va en el title).
    /// </summary>
    private static string AbreviarHuella(string hash) => hash.Length <= 12 ? hash : hash[..12] + "…";

    /// <summary>
    /// "¿qué hizo la IA y quién lo confirmó?" (MACRO_PLAN § 6.6): null sin
    /// DocumentoId significa triage previo a la creación del Documento (no
    /// aplica decisión); null con DocumentoId significa que todavía no se
    /// resolvió la revisión pendiente.
    /// </summary>
    private static string TextoDecision(RegistroAuditoriaIaDto registro) => registro switch
    {
        { DocumentoId: null } => "—",
        _ when SinDecisionPosible(registro) => "—",
        { DecisionHumana: DecisionHumanaIa.AutomaticaSinRevision } => "Automática",
        { DecisionHumana: DecisionHumanaIa.ConfirmadaManual } => "Confirmada",
        { DecisionHumana: DecisionHumanaIa.DescartadaManual } => "Descartada",
        _ => "Pendiente"
    };

    /// <summary>Un listado de personal se resuelve propuesta a propuesta y una lectura sin terminar no propuso nada: nadie decide sobre ellas.</summary>
    private static bool SinDecisionPosible(RegistroAuditoriaIaDto registro) =>
        registro.TipoEsperado == AuditoriaExtraccionIa.TipoListadoDePersonal || registro.ProveedorCodigo == AuditoriaExtraccionIa.ProveedorReserva;

    private static TonoBadge BadgeParaDecision(RegistroAuditoriaIaDto registro) => registro.DecisionHumana switch
    {
        DecisionHumanaIa.AutomaticaSinRevision => TonoBadge.Info,
        DecisionHumanaIa.ConfirmadaManual => TonoBadge.Exito,
        DecisionHumanaIa.DescartadaManual => TonoBadge.Advertencia,
        _ => TonoBadge.Info
    };

    // ---- Atajos de lista j/k/Enter (I-13 de AUDITORIA-USUARIO-AVANZADO-POST-GEN2) ----

    /// <summary>Fila enfocada por teclado; cada carga de página descarta el foco.</summary>
    private Guid? _idEnfocado;

    /// <summary>
    /// La clase de la fila junta las dos señales, que son independientes: la
    /// enfocada es donde está el cursor de teclado, la abierta es la que tiene
    /// su detalle desplegado.
    /// </summary>
    private string ClaseFila(Guid id, bool abierto)
    {
        var enfocada = _idEnfocado == id;
        return (abierto, enfocada) switch
        {
            (true, true) => "fila-abierta-auditoria-ia fila-enfocada",
            (true, false) => "fila-abierta-auditoria-ia",
            (false, true) => "fila-enfocada",
            _ => string.Empty
        };
    }

    /// <summary>
    /// "j"/"k" recorren la página visible; "Enter" despliega o pliega el
    /// detalle de la fila enfocada, que es lo único que esta pantalla abre —la
    /// misma acción que su botón "Detalle"—. "x" no tiene efecto: no hay
    /// selección múltiple, así que no hay nada que marcar.
    /// </summary>
    private Task ManejarAtajoAsync(string tecla)
    {
        var visibles = Resultado.Elementos;
        if (visibles.Count == 0) return Task.CompletedTask;

        var indice = -1;
        if (_idEnfocado is not null)
            for (var i = 0; i < visibles.Count; i++)
                if (visibles[i].Id == _idEnfocado) indice = i;

        switch (tecla)
        {
            case "j":
                _idEnfocado = visibles[Math.Min(indice + 1, visibles.Count - 1)].Id;
                break;
            case "k":
                _idEnfocado = visibles[indice <= 0 ? 0 : indice - 1].Id;
                break;
            case "Enter":
                if (indice >= 0) AlternarDetalle(visibles[indice].Id);
                break;
        }

        StateHasChanged();
        return Task.CompletedTask;
    }
}
