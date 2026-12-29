namespace CaeManager.Application.Importacion;

/// <summary>
/// Resultado de analizar (sin escribir nada todavía) la plantilla combinada
/// de Cliente + Empresas + Centros + Trabajadores (ver Project-Hydra-Negocio/tecnico/ROADMAP.md) — a
/// diferencia de IPlantillaClientesService (Fase 7), esta sí puede crear
/// Clientes empresariales y Centros nuevos. El alta del Cliente empresarial también exige actividad y prevención.
/// Cada lista ya
/// está deduplicada contra la base de datos y contra el propio archivo;
/// Omitidos/Advertencias documentan qué se dejó fuera y por qué.
/// </summary>
/// <param name="OperacionId">
/// Identidad estable de ESTA operación de análisis, generada una sola vez al analizar y
/// transportada sin tocar hasta confirmar: es la misma que lleva <see cref="PlanImportacionDto"/>
/// y la protege el mismo índice único de <c>OperacionImportacion</c>, de modo que confirmar
/// dos veces el mismo plan (doble clic, reintento, dos confirmaciones en paralelo) escribe
/// una sola vez. Analizar el mismo archivo dos veces genera dos identidades a propósito.
/// </param>
/// <param name="Clientes">
/// Cada fila de las cuatro listas lleva su <c>Fila</c> real del Excel, para que un omitido
/// detectado al escribir no se reporte con la fila 0.
/// </param>
/// <param name="ClientesOmitidos">
/// Nombre y CIF válido de las filas de Clientes que el análisis no admite por otra causa. La escritura los usa para no
/// llevar ese nombre a un Cliente empresarial con otro CIF.
/// </param>
/// <param name="ClientesCitados">
/// El Cliente empresarial al que llevaba, al analizar, cada nombre citado en Empresas y Centros que no está en la hoja
/// Clientes (<see cref="Guid.Empty"/> si llevaba a varios). Con «Reemplazar», si uno lleva ya a otro, no se escribe nada.
/// </param>
public record PlanImportacionCombinadaDto(
    Guid OperacionId,
    IReadOnlyList<ClienteImportadoDto> Clientes,
    IReadOnlyList<EmpresaCombinadaImportadaDto> Empresas,
    IReadOnlyList<CentroImportadoDto> Centros,
    IReadOnlyList<TrabajadorImportadoDto> Trabajadores,
    IReadOnlyList<ItemImportacionDto> Advertencias,
    IReadOnlyList<ItemImportacionDto> Omitidos,
    IReadOnlyList<ClienteOmitidoDto>? ClientesOmitidos = null,
    IReadOnlyDictionary<string, Guid>? ClientesCitados = null,
    // La vista previa ya quitó alguna Empresa propia por el límite (D-P11): la confirmación no la verá, y aun así tiene
    // que avisar a Soporte TALVEG.
    bool LimiteEmpresaRechazado = false)
{
    // Por fila de cada hoja. «Reemplazar» exige la misma identidad que en la vista previa.
    // Guid.Empty indica que la clave no identificaba una única ficha.
    public IReadOnlyDictionary<int, Guid>? ClientesAlAnalizar { get; init; }
    public IReadOnlyDictionary<int, Guid>? EmpresasAlAnalizar { get; init; }
    public IReadOnlyDictionary<int, Guid>? CentrosAlAnalizar { get; init; }
    public IReadOnlyDictionary<int, Guid>? TrabajadoresAlAnalizar { get; init; }
    // Por fila de Trabajadores, incluso para DNI nuevos sin fila en Empresas.
    public IReadOnlyDictionary<int, Guid>? EmpleadorasAlAnalizar { get; init; }
}

public record ClienteOmitidoDto(string RazonSocial, string Cif);

/// <summary>Rótulos fijos del archivo, comunes a la descarga, las instrucciones y los lectores.</summary>
public static class ColumnasAltaContraparte
{
    public const string Cnae = "CNAE";
    public const string OrganizacionSpa = "Organización SPA";
}

public record ClienteImportadoDto(string RazonSocial, string Cif, bool EsCritico, bool YaExiste, int Fila = 0,
    string? Cnae = null, string? OrganizacionSpa = null);

/// <param name="ClientesDescartados">
/// Clientes empresariales que el archivo cita para esta Empresa y que el análisis dejó fuera de
/// <paramref name="ClientesAsociados"/>, sea cual sea la causa (el plan no la distingue). Con alguno, lo que falta en
/// <paramref name="ClientesAsociados"/> no significa que el archivo lo quitara: la escritura no cierra ninguna Relación
/// Empresarial de la fila.
/// </param>
/// <param name="ClientesConRelacion">
/// Los Clientes empresariales con Relación Empresarial vigente con esta Empresa al analizar, dentro del ámbito de quien carga.
/// La escritura solo cierra Relaciones de esta lista; si tuviera que cerrar otra, o la lista falta, no escribe nada.
/// </param>
public record EmpresaCombinadaImportadaDto(
    string RazonSocial, IReadOnlyList<string> ClientesAsociados, bool YaExiste, int Fila = 0,
    IReadOnlyList<string>? ClientesDescartados = null, IReadOnlyList<Guid>? ClientesConRelacion = null);

public record CentroImportadoDto(
    string Nombre,
    string RazonSocialCliente,
    string RazonSocialEmpresa,
    string? CodigoCentro,
    string? Direccion,
    string? Contacto,
    DateOnly? ContratoVigenteHasta,
    bool YaExiste,
    int Fila = 0);
