namespace CaeManager.Domain.Configuracion;

/// <summary>
/// Fila única de configuración global (ver Project-Hydra-Negocio/tecnico/DATABASE.md, hoja "Parametros"
/// del Excel original) — por eso el repositorio no recibe Id, solo expone
/// "la" instancia.
/// </summary>
public interface IParametroSistemaRepository
{
    Task<ParametroSistema> ObtenerAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sube en la base la generación de la política de la extensión del Tenant actual
    /// (<see cref="ParametroSistema.GeneracionPoliticaExtension"/>, decisión del 2026-11-16, #2294) si
    /// <paramref name="minutosInactividadSesion"/> acorta el plazo de inactividad que tiene la base; ampliarlo o dejarlo
    /// igual no la sube. Es una sola sentencia que compara y suma sobre la última versión confirmada de la fila, y que la
    /// deja bloqueada hasta el final de la transacción en curso: dos acortamientos a la vez suman dos y nadie cambia el
    /// plazo entre la comparación y el guardado. Se llama dentro de una transacción y antes de leer y guardar la fila.
    /// Con plazo nulo solo toma el bloqueo para el cambio de segundo factor, sin tocar la generación.
    /// Devuelve <c>false</c>, sin cambiar nada, si no hay exactamente una fila de ajustes visible.
    /// </summary>
    Task<bool> SubirGeneracionPoliticaExtensionSiAcortaAsync(int? minutosInactividadSesion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Solo para aprovisionar la fila única de un tenant recién creado (ver
    /// CrearClienteDeleganteCommand) — el tenant #1 la recibe por HasData de
    /// migración y nunca pasa por aquí.
    /// </summary>
    void Agregar(ParametroSistema parametro);
}
