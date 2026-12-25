namespace CaeManager.Application.Importacion;

/// <summary>
/// Resultado de analizar (sin escribir nada todavía) la plantilla combinada
/// de Cliente + Empresas + Centros + Trabajadores (ver Project-Hydra-Negocio/tecnico/ROADMAP.md) — a
/// diferencia de IPlantillaClientesService (Fase 7), esta sí puede crear
/// Clientes y Centros nuevos porque recoge CIF y Empresa, los datos que
/// Fase 10 dejó sin cubrir en las plantillas simplificadas. Cada lista ya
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
public record PlanImportacionCombinadaDto(
    Guid OperacionId,
    IReadOnlyList<ClienteImportadoDto> Clientes,
    IReadOnlyList<EmpresaCombinadaImportadaDto> Empresas,
    IReadOnlyList<CentroImportadoDto> Centros,
    IReadOnlyList<TrabajadorImportadoDto> Trabajadores,
    IReadOnlyList<ItemImportacionDto> Advertencias,
    IReadOnlyList<ItemImportacionDto> Omitidos);

public record ClienteImportadoDto(string RazonSocial, string Cif, bool EsCritico, bool YaExiste, int Fila = 0);

/// <param name="ClientesDescartados">
/// Clientes empresariales que el archivo cita para esta Empresa y que el análisis dejó fuera de
/// <paramref name="ClientesAsociados"/>, sea cual sea la causa (el plan no la distingue). Con alguno, lo que falta en
/// <paramref name="ClientesAsociados"/> no significa que el archivo lo quitara: la escritura no cierra ninguna Relación
/// Empresarial de la fila.
/// </param>
public record EmpresaCombinadaImportadaDto(
    string RazonSocial, IReadOnlyList<string> ClientesAsociados, bool YaExiste, int Fila = 0,
    IReadOnlyList<string>? ClientesDescartados = null);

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
