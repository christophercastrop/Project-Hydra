using System.Resources;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;

namespace CaeManager.Application.Empresas;

/// <summary>
/// Comprobación previa de los dos índices únicos de identidad de Empresa,
/// <c>IX_Empresas_TenantId_Cif</c> e <c>IX_Empresas_TenantId_RazonSocial</c>. Ambos incluyen
/// las Empresas dadas de baja del Tenant propietario. En altas y ediciones, el detalle de la baja
/// se muestra con ámbito del Tenant entero o si la Empresa está dentro del ámbito efectivo del usuario.
/// </summary>
public static class DuplicadosEmpresa
{
    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.Empresas.Recursos.ErroresEmpresa", typeof(DuplicadosEmpresa).Assembly);

    public static Error ErrorDuplicado(bool dadaDeBaja, string codigo = "Empresa.CifDuplicado") =>
        Crear(esRazonSocial: false, dadaDeBaja, codigo);

    public static Error ErrorRazonSocialDuplicada(bool dadaDeBaja, string codigo = "Empresa.RazonSocialDuplicada") =>
        Crear(esRazonSocial: true, dadaDeBaja, codigo);

    internal static Error ErrorIdentidadDuplicada(bool esRazonSocial, string prefijoCodigo, bool dadaDeBaja = false) =>
        Crear(esRazonSocial, dadaDeBaja, prefijoCodigo + (esRazonSocial ? ".RazonSocialDuplicada" : ".CifDuplicado"));

    /// <summary>Comprueba la unicidad en todo el Tenant propietario. El pipeline añade el detalle de una baja visible.</summary>
    internal static async Task<Result<Guid>?> ComprobarAltaAsync(IEmpresaRepository repositorio, string razonSocial,
        string? cif, string prefijoCodigo, CancellationToken cancellationToken)
    {
        var activas = await repositorio.ListarActivasPorRazonSocialAsync(razonSocial, cancellationToken);
        if (activas.Count != 0)
            return new ConflictoAltaEmpresa(activas, esRazonSocial: true, prefijoCodigo);

        if (!string.IsNullOrWhiteSpace(razonSocial)
            && await repositorio.ObtenerDuplicadaPorRazonSocialAsync(razonSocial, cancellationToken: cancellationToken) is { } porRazonSocial)
            return new ConflictoAltaEmpresa([porRazonSocial], esRazonSocial: true, prefijoCodigo);

        if (string.IsNullOrWhiteSpace(cif))
            return null;

        var porCif = await repositorio.ObtenerDuplicadaPorCifAsync(cif, cancellationToken: cancellationToken);
        return porCif is null ? null : new ConflictoAltaEmpresa([porCif], esRazonSocial: false, prefijoCodigo);
    }

    internal static async Task<Error?> ComprobarEdicionAsync(IEmpresaRepository repositorio, IAlcanceDatosService alcance,
        string razonSocial, string? cif, Guid excluirId, string prefijoCodigo, CancellationToken cancellationToken)
    {
        if (await repositorio.ExisteConRazonSocialAsync(razonSocial, excluirId, cancellationToken))
            return ErrorIdentidadDuplicada(esRazonSocial: true, prefijoCodigo);

        if (!string.IsNullOrWhiteSpace(razonSocial)
            && await repositorio.ObtenerDuplicadaPorRazonSocialAsync(razonSocial, excluirId, cancellationToken) is { } porRazonSocial)
            return ErrorIdentidadDuplicada(esRazonSocial: true, prefijoCodigo,
                porRazonSocial.EstaEliminado && await PuedeDetallarBajaAsync(alcance, porRazonSocial, cancellationToken));

        if (!string.IsNullOrWhiteSpace(cif)
            && await repositorio.ObtenerDuplicadaPorCifAsync(cif, excluirId, cancellationToken) is { } porCif)
            return ErrorIdentidadDuplicada(esRazonSocial: false, prefijoCodigo,
                porCif.EstaEliminado && await PuedeDetallarBajaAsync(alcance, porCif, cancellationToken));

        return null;
    }

    internal static async Task<bool> PuedeDetallarBajaAsync(IAlcanceDatosService alcance, Empresa baja, CancellationToken cancellationToken)
    {
        // Las listas del ámbito del Tenant entero pueden omitir las Empresas dadas de baja.
        if (await alcance.AlcanzaElTenantEnteroAsync(cancellationToken))
            return true;

        // En un ámbito acotado, el detalle de baja usa la misma comprobación por fila que la restauración.
        return baja switch
        {
            { NivelServicio: not null } => await alcance.SubcontrataEliminadaParaGestionVisibleAsync(baja.Id, cancellationToken),
            { EsCritico: not null } => await alcance.ClienteVisibleAsync(baja.Id, cancellationToken),
            _ => await alcance.EmpresaParaGestionVisibleAsync(baja.Id, cancellationToken)
        };
    }

    /// <summary>
    /// Ningún comando de edición cambia el CIF de la Empresa contratista de un contrato de acceso vinculado y no finalizado
    /// (<see cref="IUsoCifEmpresaContratista"/>).
    /// </summary>
    public static Error ErrorCifConContratoVinculado() =>
        Error.Crear("Empresa.CifConContratoVinculado", Textos.GetString("CifConContratoVinculado")!);

    /// <summary>
    /// Con el CIF nuevo, los Trabajadores de la Empresa superarían un límite de un contrato de acceso en el que están asignados.
    /// </summary>
    public static Error ErrorCifSuperaLimite(bool centroDeBaja = false) =>
        Error.Crear("Empresa.CifSuperaLimite", Textos.GetString(centroDeBaja ? "CifSuperaLimiteCentroDeBaja" : "CifSuperaLimite")!);

    /// <summary>
    /// La Empresa es subcontratista activa en un contrato de acceso vinculado y con límite de Trabajadores: su CIF dice en qué
    /// límite cuentan.
    /// </summary>
    public static Error ErrorCifDeSubcontratistaConLimite() =>
        Error.Crear("Empresa.CifDeSubcontratistaConLimite", Textos.GetString("CifDeSubcontratistaConLimite")!);

    /// <summary>
    /// La guarda del CIF (DECISION_LOG 2026-12-05) que comparten <c>EditarEmpresaCommand</c>, <c>EditarClienteCommand</c>
    /// y <c>EditarSubcontrataCommand</c>: los tres escriben el CIF de la misma Empresa. Cada handler la llama después de
    /// comprobar la cartera, la versión y los duplicados, y le pasa en <paramref name="escribir"/> todo lo que escribe, el
    /// guardado incluido.
    /// <para>
    /// Si el CIF no cambia (comparado con <see cref="CifNormalizado"/>), no pregunta al puerto y escribe como siempre. Si
    /// cambia, escribe dentro de <see cref="IUsoCifEmpresaContratista.EjecutarConContratosBloqueadosAsync"/>: la comprobación
    /// y el guardado van en la misma transacción, con la Empresa y sus contratos de acceso bloqueados, así que un vínculo no
    /// puede colarse entre las dos. Con un contrato vinculado y no finalizado no escribe nada, y si con el CIF nuevo se supera
    /// un límite de Trabajadores tampoco queda nada escrito. Tampoco se cambia el de una subcontratista activa de un contrato
    /// vinculado que tiene algún límite. Sin el puerto registrado, un
    /// cambio de CIF falla cerrado.
    /// </para>
    /// </summary>
    public static Task<Result> EscribirConGuardaDeCifAsync(
        IUsoCifEmpresaContratista? usoCifEmpresaContratista, Empresa empresa, string? cifNuevo,
        Func<CancellationToken, Task<Result>> escribir, CancellationToken cancellationToken)
    {
        if (CifNormalizado(cifNuevo) == CifNormalizado(empresa.Cif))
            return escribir(cancellationToken);

        var usoCif = usoCifEmpresaContratista ?? throw new InvalidOperationException(
            $"{nameof(IUsoCifEmpresaContratista)} no está registrado: sin él no se puede decidir si el CIF de la empresa se puede cambiar.");
        return usoCif.EjecutarConContratosBloqueadosAsync(empresa.Id, (bloqueado, ct) => bloqueado
            ? Task.FromResult(Result.Fallo(ErrorCifConContratoVinculado()))
            : escribir(ct), cancellationToken);
    }

    /// <summary>
    /// El CIF tal como lo guarda <c>Empresa.EstablecerCif</c> y lo compara <see cref="ComprobarAsync"/>: recortado y en
    /// mayúsculas, y <c>null</c> si está vacío.
    /// </summary>
    public static string? CifNormalizado(string? cif) =>
        string.IsNullOrWhiteSpace(cif) ? null : cif.Trim().ToUpperInvariant();

    /// <summary>Error de la importación combinada: nombra el CIF de la fila para que se pueda localizar.</summary>
    public static Error ErrorDeBajaEnImportacion(string cif) =>
        Error.Crear("Empresa.CifDeBaja", string.Format(
            System.Globalization.CultureInfo.CurrentCulture, Textos.GetString("CifDeBajaEnImportacion")!, cif.Trim().ToUpperInvariant()));

    public static async Task<Error?> ComprobarAsync(IEmpresaRepository repositorio, string? cif,
        Guid? excluirId = null, string codigo = "Empresa.CifDuplicado", CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(cif))
            return null;
        var duplicada = await repositorio.ObtenerDuplicadaPorCifAsync(cif, excluirId, cancellationToken);
        return duplicada is null ? null : ErrorDuplicado(duplicada.EstaEliminado, codigo);
    }

    /// <summary>
    /// Lo que rechazaría <c>IX_Empresas_TenantId_RazonSocial</c>: misma razón social recortada, sin
    /// cambiar mayúsculas, bajas incluidas. No sustituye la regla de los comandos de alta y edición,
    /// que además rechazan una Empresa activa con la misma razón social en otras mayúsculas
    /// (<see cref="IEmpresaRepository.ExisteConRazonSocialAsync"/>).
    /// </summary>
    public static async Task<Error?> ComprobarRazonSocialAsync(IEmpresaRepository repositorio, string? razonSocial,
        Guid? excluirId = null, string codigo = "Empresa.RazonSocialDuplicada", CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(razonSocial))
            return null;
        var duplicada = await repositorio.ObtenerDuplicadaPorRazonSocialAsync(razonSocial, excluirId, cancellationToken);
        return duplicada is null ? null : ErrorRazonSocialDuplicada(duplicada.EstaEliminado, codigo);
    }

    private static Error Crear(bool esRazonSocial, bool dadaDeBaja, string codigo) => dadaDeBaja
        ? Error.Crear(esRazonSocial ? "Empresa.RazonSocialDeBaja" : "Empresa.CifDeBaja",
            Textos.GetString(esRazonSocial ? "RazonSocialDeBaja" : "CifDeBaja")!)
        : Error.Crear(codigo, Textos.GetString(esRazonSocial ? "RazonSocialDuplicada" : "CifDuplicado")!);
}

/// <summary>El fallo del handler identifica el dato duplicado. Las Empresas candidatas quedan dentro del pipeline.</summary>
internal sealed class ConflictoAltaEmpresa(IReadOnlyList<Empresa> duplicadas, bool esRazonSocial, string prefijoCodigo)
    : Result<Guid>(default, false, DuplicadosEmpresa.ErrorIdentidadDuplicada(esRazonSocial, prefijoCodigo))
{
    internal IReadOnlyList<Empresa> Duplicadas { get; } = duplicadas;
    internal bool EsRazonSocial { get; } = esRazonSocial;
}
