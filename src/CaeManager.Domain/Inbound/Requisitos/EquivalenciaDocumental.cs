using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;

namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>
/// Equivalencia entre documentos del Tenant TCE (IN-07): un tipo de documento que, además del suyo, cubre un requisito de
/// plantilla. Varias filas con el mismo tipo hacen que un certificado cubra varios requisitos. No es la lista de
/// <see cref="RequisitoPlantilla.Equivalencias"/>, que es texto libre de lo que se acepta de un extranjero.
///
/// <para>
/// Solo cubre un requisito del mismo sujeto (un documento de Trabajador no acredita a la Empresa contratista) y nunca el
/// suyo propio. Nunca recae en un requisito de nivel N1 (<see cref="NivelExigencia.N1"/>, el nivel de origen del requisito, no
/// su <see cref="RequisitoPlantilla.Origen"/>): es una exigencia legal y no se sustituye por otro tipo de documento (Chris,
/// 2026-12-05); lo impone <see cref="Crear"/> y el Command lo devuelve como error propio. La base no lo repite con un CHECK,
/// de modo que un requisito que sube a N1 con una equivalencia activa la conserva. Una equivalencia activa solo acredita
/// el nivel al que apunta y solo si ninguno de los dos tipos está archivado. Archivar cualquiera de ellos mantiene el bloqueo
/// por «No apto» vigente del tipo equivalente. Retirar la equivalencia (<see cref="Activa"/> a falso) elimina ambos efectos.
/// </para>
/// </summary>
public sealed class EquivalenciaDocumental : EntidadBase
{
    public const string MensajeTipoArchivado = "Un tipo de documento archivado no cubre requisitos.";

    /// <summary>Tipo de documento del Tenant TCE que cubre el requisito.</summary>
    public Guid TipoDocumentoId { get; private set; }

    public Guid RequisitoId { get; private set; }

    public bool Activa { get; private set; } = true;

    private EquivalenciaDocumental()
    {
    }

    /// <summary>
    /// Si el requisito admite equivalencias: todo el que no es de nivel N1. Es la misma pregunta que le hace el Command para
    /// devolver su error propio y que <see cref="Crear"/> impone, para que no haya dos reglas.
    /// </summary>
    public static bool AdmiteEquivalencias(RequisitoPlantilla requisito)
    {
        ArgumentNullException.ThrowIfNull(requisito);
        return requisito.NivelOrigen != NivelExigencia.N1;
    }

    public static EquivalenciaDocumental Crear(TipoDocumento tipo, RequisitoPlantilla requisito)
    {
        ArgumentNullException.ThrowIfNull(tipo);
        ArgumentNullException.ThrowIfNull(requisito);
        if (!AdmiteEquivalencias(requisito))
            throw new InvalidOperationException("Un requisito legal (N1) no admite equivalencias: no se sustituye por otro documento.");
        if (!requisito.Activo)
            throw new InvalidOperationException("Un requisito retirado no recibe equivalencias.");
        if (tipo.Archivado)
            throw new InvalidOperationException(MensajeTipoArchivado);
        if (tipo.Id == requisito.TipoDocumentoId)
            throw new ArgumentException("El tipo del propio requisito ya lo cubre: no es una equivalencia.", nameof(tipo));
        if (RequisitoPlantilla.EntidadDe(tipo) != requisito.Entidad)
            throw new ArgumentException("Un documento solo cubre requisitos de su mismo sujeto.", nameof(tipo));

        return new EquivalenciaDocumental { TipoDocumentoId = tipo.Id, RequisitoId = requisito.Id };
    }

    public void Retirar() => Activa = false;
}
