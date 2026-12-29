namespace CaeManager.Domain.Plantillas;

/// <summary>Clasificación de las fuentes de dato de una plantilla según de quién hablan. Es la única: quien la necesite la lee de aquí.</summary>
public static class FuentesDePlantilla
{
    /// <summary>
    /// Escriben los datos de la Empresa con la que se generó, que en una plantilla de Trabajador es la del Centro elegido y puede no ser la
    /// suya. Solo son propias del titular si <see cref="DocumentoGenerado.EmpresaId"/> es su Empresa.
    /// </summary>
    public static IReadOnlyList<FuenteDatoPlantilla> FuentesDeLaEmpresa { get; } =
    [
        FuenteDatoPlantilla.EmpresaRazonSocial, FuenteDatoPlantilla.EmpresaCif, FuenteDatoPlantilla.EmpresaResponsablePrl,
        FuenteDatoPlantilla.EmpresaRepresentanteLegal, FuenteDatoPlantilla.EmpresaContactoCae,
    ];

    /// <summary>
    /// Fuentes que no escriben datos del Centro ni de su Cliente empresarial; incluye <see cref="FuentesDeLaEmpresa"/>, con su condición.
    /// Con cualquier otra, también una futura, el PDF generado puede llevarlos. <see cref="FuenteDatoPlantilla.Manual"/> y
    /// <see cref="FuenteDatoPlantilla.Constante"/> faltan a propósito: las escribe una persona y pueden decir cualquier cosa.
    /// </summary>
    public static IReadOnlyList<FuenteDatoPlantilla> FuentesSinDatosDelCliente { get; } =
    [
        .. FuentesDeLaEmpresa,
        FuenteDatoPlantilla.TrabajadorNombreCompleto, FuenteDatoPlantilla.TrabajadorDni, FuenteDatoPlantilla.TrabajadorPuesto,
        FuenteDatoPlantilla.DocumentoFechaGeneracion,
    ];
}
