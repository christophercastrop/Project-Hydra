namespace CaeManager.Application.Tenants;

/// <summary>
/// El catálogo de tipos de documento con el que nace un Tenant dado de alta. Es un puerto porque la lista vive en
/// Infrastructure (<c>TipoDocumentoSeedData</c>), de la que Application no depende: cada alta la pide aquí y ninguna la repite.
/// </summary>
public interface ICatalogoInicialTenant
{
    /// <summary>
    /// Añade al contexto una copia propia y editable del catálogo, sin guardar: la confirma el guardado del alta, en su misma
    /// transacción. Se llama dentro del ámbito explícito del Tenant nuevo, que es el que sella las filas, y en cada intento de
    /// la transacción, porque cada llamada crea entidades nuevas. Sin los tipos de salud (D7), salvo el certificado de aptitud,
    /// que nace marcado «solo conclusión de aptitud» (Chris, 2026-12-19).
    /// </summary>
    void AgregarAlTenantActivo();
}
