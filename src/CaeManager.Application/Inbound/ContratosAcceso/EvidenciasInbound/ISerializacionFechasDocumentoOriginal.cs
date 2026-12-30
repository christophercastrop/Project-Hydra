using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>Solo vive durante la revisión. El número no se expone a la serialización ni al texto de los comandos.</summary>
public sealed class NumeroIdentidadVisto(string? numero)
{
    private readonly string? _normalizado = ValidadorIdentificacion.Normalizar(numero);

    public bool CoincideCon(string? actual) => _normalizado == ValidadorIdentificacion.Normalizar(actual);
}

/// <summary>
/// Comprueba la Asignación de Cartera antes del listado, antes de bloquear el Documento original y después de la espera.
/// La traza del listado se confirma en autocommit. La operación recibe el Documento listado y las fechas obtenidas
/// con el bloqueo de fila, que dura hasta que termina la transacción del veredicto. Si se aporta la referencia de la
/// apertura autorizada, el bloqueo comprueba si sigue siendo el binario que puede copiarse.
/// <c>esCertificadoAptitud</c> dice si el original listado era de un tipo marcado «solo conclusión de aptitud»: el binario
/// solo coincide si la marca sigue igual con la fila bloqueada. Sin él, el binario de un certificado nunca coincide, y así
/// queda fuera del veredicto previo, del lote y del modo sombra.
/// <c>confirmarOConservarEfectos</c> se invoca si se confirma el COMMIT o si un fallo impide confirmar el rollback.
/// Permite conservar los efectos externos que podría referenciar una evidencia confirmada.
/// </summary>
public interface ISerializacionFechasDocumentoOriginal
{
    /// <summary>
    /// Regla para toda validación manual. Se invoca dentro de EjecutarAsync con el Documento bloqueado.
    /// La Empresa no tiene Trabajador. Para una persona deben coincidir el número visto, todas las
    /// lecturas preparadas y la ficha que se vuelve a leer tras bloquear al Trabajador.
    /// </summary>
    Task<bool> CotejarNumeroVistoAsync(NumeroIdentidadVisto? vista, Guid tenantOrigen, Guid contratoId,
        Guid? trabajadorEsperado, DocumentoInboundDto listado, CancellationToken dentro,
        IEnumerable<DocumentoInboundDto>? preparados = null)
    {
        if (listado.TrabajadorId != trabajadorEsperado)
            return Task.FromResult(false);
        if (trabajadorEsperado is not { } trabajadorId)
            return Task.FromResult(true);
        if (vista is null || vista.CoincideCon(null) || !vista.CoincideCon(listado.TrabajadorDni)
            || preparados?.Any(d => d.DocumentoId != listado.DocumentoId || d.TrabajadorId != trabajadorId
                || !vista.CoincideCon(d.TrabajadorDni)) == true)
            return Task.FromResult(false);

        return CoincideIdentidadBajoBloqueoAsync(tenantOrigen, contratoId, listado.DocumentoId, trabajadorId, vista, dentro);
    }

    /// <summary>Con el Documento bloqueado, mantiene al Trabajador bloqueado hasta el fin de esta transacción.</summary>
    Task<bool> CoincideIdentidadBajoBloqueoAsync(Guid tenantOrigen, Guid contratoId, Guid documentoId,
        Guid trabajadorId, NumeroIdentidadVisto vista, CancellationToken dentro);

    /// <summary>Repite la autorización y el bloqueo para otro contrato del lote dentro de la misma transacción.</summary>
    Task<FechasDocumentoOriginalBloqueado?> BloquearAsync(
        Guid contratoAccesoId, Guid documentoId, string? referenciaArchivoAutorizado, CancellationToken dentro);

    Task<TResult> EjecutarAsync<TResult>(
        Guid contratoAccesoId, Guid documentoId, string? referenciaArchivoAutorizado,
        Func<CancellationToken, Task<TResult?>> comprobarCartera,
        Func<DocumentoInboundDto?, FechasDocumentoOriginalBloqueado?, CancellationToken, Task<TResult>> operacion,
        CancellationToken cancellationToken, Action? confirmarOConservarEfectos = null,
        bool esCertificadoAptitud = false) where TResult : Result;
}

public sealed record FechasDocumentoOriginalBloqueado(DateOnly FechaEmision, DateOnly? FechaVencimiento, bool ArchivoCoincide)
{
    public bool CoincidenCon(DocumentoInboundDto listado) =>
        FechaEmision == listado.FechaEmision && FechaVencimiento == listado.FechaVencimiento;
}
