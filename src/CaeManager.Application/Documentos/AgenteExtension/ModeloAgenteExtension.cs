using CaeManager.Domain.Common;

namespace CaeManager.Application.Documentos.AgenteExtension;

/// <summary>Lo que la extensión ha leído de la página del portal. Todo su texto es un dato no fiable.</summary>
public sealed record LecturaAgente(
    string Url, string? Titulo, string? Texto,
    IReadOnlyList<FormularioLeido>? Formularios, IReadOnlyList<ElementoLeido>? Elementos);

public sealed record FormularioLeido(string Ref, string? Metodo, string? Texto, string? Huella);

public sealed record OpcionLeida(string Ref, string? Texto);

/// <param name="ExigeConfirmacion">Sin valor cuenta como que la exige: la omisión no puede ahorrar una confirmación.</param>
public sealed record ElementoLeido(
    string Ref, string Tipo, string? Etiqueta = null, string? Formulario = null, string? Valor = null,
    IReadOnlyList<OpcionLeida>? Opciones = null, bool Deshabilitado = false, bool? ExigeConfirmacion = null);

public sealed record ResultadoAnteriorAgente(bool Ok, string? Detalle);

/// <summary>Una acción del catálogo cerrado que la extensión ejecuta. Los campos que no aplican van a <c>null</c>.</summary>
public sealed record AccionAgente(
    string Tipo, string? Ref = null, string? OpcionRef = null, string? Valor = null, string? Url = null,
    Guid? AcreditacionId = null, string? Huella = null, ConfirmacionAgente? Confirmacion = null, string? Motivo = null);

public sealed record ConfirmacionAgente(Guid Id, string Clase, string Titulo, string Detalle);

public sealed record ProgresoAgente(int Paso, int Tope, string Texto);

public static class TiposAccionAgente
{
    public const string Leer = "leer";
    public const string Pulsar = "pulsar";
    public const string Rellenar = "rellenar";
    public const string Elegir = "elegir";
    public const string IrA = "irA";
    public const string Adjuntar = "adjuntar";
    public const string PedirConfirmacion = "pedirConfirmacion";
    public const string Terminar = "terminar";
    public const string PedirAyuda = "pedirAyuda";

    public static readonly IReadOnlyList<string> Todos =
        [Leer, Pulsar, Rellenar, Elegir, IrA, Adjuntar, PedirConfirmacion, Terminar, PedirAyuda];
}

public static class ClasesConfirmacionAgente
{
    public const string Alta = "alta";
    public const string Asignacion = "asignacion";
    public const string Envio = "envio";

    public static readonly IReadOnlyList<string> Todas = [Alta, Asignacion, Envio];
}

/// <summary>Una Acreditación pendiente de la tarea. <paramref name="Alias"/> es el nombre con el que la ve el modelo.</summary>
public sealed record DocumentoTareaAgente(Guid AcreditacionId, string Nombre, string Alias, bool Adjuntado);

/// <summary>Los datos vigentes de la tarea, leídos de TALVEG en cada paso.</summary>
/// <param name="Valores">Nombre del dato a su valor. Solo lleva los que TALVEG tiene: lo que falta no se ofrece.</param>
public sealed record DatosTareaAgente(
    string Trabajador, string? Dni, string Centro, string Plataforma,
    IReadOnlyDictionary<string, string> Valores, IReadOnlyList<DocumentoTareaAgente> Documentos);

/// <summary>Lo que hace falta para volver a comprobar la acción cuando la persona la acepta.</summary>
public sealed record ConfirmacionPendienteAgente(
    Guid Id, string Ref, string Huella, string Clase, IReadOnlyList<string> DocumentosIdentidad);

/// <summary>
/// La tarea entre un paso y el siguiente. No se guarda en la base: viaja cifrada en la extensión, ligada al usuario, al
/// Tenant y a la Asignación de Operación con los que se abrió. No da autoridad: el alcance se vuelve a comprobar en cada paso.
/// </summary>
public sealed record EstadoTareaAgente(
    Guid TareaId, Guid UsuarioId, Guid TenantId, Guid? AsignacionOperacionId,
    Guid ProveedorPlataformaCaeId, Guid CentroId, Guid TrabajadorId,
    IReadOnlyList<Guid> Acreditaciones, IReadOnlyList<Guid> Adjuntadas,
    int Paso, int RechazosSeguidos, IReadOnlyList<string> Historial,
    Guid? AdjuntoEnCurso = null, ConfirmacionPendienteAgente? Confirmacion = null);

public sealed record ResumenTareaAgente(
    string Trabajador, string Centro, string Plataforma, IReadOnlyList<DocumentoTareaAgente> Documentos);

public sealed record AperturaTareaAgente(EstadoTareaAgente Estado, ResumenTareaAgente Resumen);

public sealed record PasoTareaAgente(EstadoTareaAgente Estado, AccionAgente Accion, ProgresoAgente Progreso);

/// <summary>Lo que recibe el decisor: textos ya preparados por <see cref="ReglasAgenteExtension"/>, sin valores de campos.</summary>
/// <param name="UsarRespaldo">Tras dos fallos seguidos decide el modelo de respaldo.</param>
/// <param name="Lectura">
/// La página sin preparar. Solo para un decisor que se ejecuta dentro de TALVEG: a un proveedor de IA van
/// <paramref name="Objetivo"/>, <paramref name="Progreso"/> y <paramref name="Pagina"/>, y nada más.
/// </param>
/// <param name="Datos">Los datos de la tarea, con sus valores. La misma limitación que <paramref name="Lectura"/>.</param>
/// <param name="AnteriorFallida">Si la extensión no pudo hacer la acción anterior.</param>
public sealed record PeticionDecisorAgente(
    string Objetivo, string Progreso, string Pagina, bool UsarRespaldo,
    LecturaAgente Lectura, DatosTareaAgente Datos, bool AnteriorFallida);

/// <summary>Lo que propone el decisor. No es una acción: pasa antes por <see cref="ReglasAgenteExtension.Evaluar"/>.</summary>
/// <param name="Dato">El nombre del dato, nunca su valor.</param>
/// <param name="Documento">El alias del documento de la tarea.</param>
public sealed record PropuestaDecisorAgente(
    string Tipo, string? Ref = null, string? OpcionRef = null, string? Dato = null, string? Url = null,
    string? Documento = null, string? Clase = null, string? Motivo = null);

/// <summary>Elige la siguiente acción de la tarea. Un fallo significa que no hay propuesta utilizable.</summary>
public interface IDecisorAgenteExtension
{
    Task<Result<PropuestaDecisorAgente>> DecidirAsync(PeticionDecisorAgente peticion, CancellationToken cancellationToken = default);
}