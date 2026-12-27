using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros;

/// <summary>
/// Requisitos documentales con los que nace todo Centro de un Cliente empresarial, lo cree la pantalla o una importación.
/// No guarda: las filas van en el mismo guardado que el Centro.
/// </summary>
public interface IRequisitosMinimosDeCentro
{
    Task AgregarAsync(IReadOnlyCollection<Guid> centroIds, CancellationToken cancellationToken);
}

public class RequisitosMinimosDeCentro(
    ITiposDocumentoQueryContext tiposDocumentoContext, ITipoDocumentoCentroRepository repositorio) : IRequisitosMinimosDeCentro
{
    /// <summary>
    /// Catálogo mínimo por defecto de todo Centro nuevo (Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md
    /// § 0.4) — se busca por Nombre, no por Id fijo: los Id de
    /// <c>TipoDocumentoSeedData</c> son del catálogo semilla del tenant #1
    /// únicamente (cada tenant recibe su propia copia editable al
    /// aprovisionarse, ver Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 7), así que referenciarlos
    /// por Id aquí crearía una fila cruzando tenants. Si un TENANT concreto
    /// no tiene (o renombró) alguno de estos tipos para su propio catálogo,
    /// simplemente no se añade esa fila — degradación silenciosa deliberada,
    /// no un error de alta de Centro: personalizar el catálogo es legítimo.
    ///
    /// Lo que esto NO cubre (auditoría Módulo 5, hueco arquitectónico): si el
    /// CATÁLOGO SEMILLA (<see cref="TipoDocumentoSeedData"/>) renombra uno de
    /// estos cuatro nombres en una futura limpieza (como ya pasó con la T3,
    /// ver su doc-comment), todo tenant aprovisionado DESPUÉS de ese cambio
    /// nacería con el catálogo mínimo incompleto para siempre, en silencio —
    /// nadie personalizó nada, es la propia semilla la que dejó de casar.
    /// CatalogoMinimoCentroCasaConSemillaTests (CaeManager.Architecture.Tests)
    /// es el ratchet que falla en CI si eso ocurre — este campo es público a
    /// propósito para que ese test pueda referenciarlo.
    /// </summary>
    public static readonly string[] Nombres =
    [
        "Certificado de aptitud médica",
        "Entrega de EPI",
        "Formación PRL del puesto",
        "Información de riesgos del puesto"
    ];

    public async Task AgregarAsync(IReadOnlyCollection<Guid> centroIds, CancellationToken cancellationToken)
    {
        if (centroIds.Count == 0) return;

        var tipoIds = await tiposDocumentoContext.TiposDocumento
            .Where(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador && Nombres.Contains(t.Nombre))
            .Select(t => t.Id)
            .ToListAsync(cancellationToken);

        foreach (var centroId in centroIds)
            foreach (var tipoId in tipoIds)
                repositorio.Agregar(new TipoDocumentoCentro(tipoId, centroId, incluido: true));
    }
}
