using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.CatalogoBase;

/// <summary>
/// Un requisito del catálogo base de Plataforma, con la norma que lo funda y su nivel de exigencia
/// (CONTRATO-ACCESO-ACTIVIDAD-Y-REQUISITOS § 4.1, capa 1). No es un <c>TipoDocumento</c>: esos son del Tenant, y el
/// Tenant TCE liga cada requisito de base a los suyos en su plantilla.
///
/// <para>
/// <b>Catálogo global, sin Tenant</b>, como <see cref="RiesgoCatalogo"/>: el runtime solo lo lee y su contenido espera
/// a la revisión de un técnico habilitado (CA-7). Se retira con <see cref="Activo"/>, no se borra.
/// </para>
/// </summary>
public sealed class RequisitoBase : Entity
{
    public string Codigo { get; private set; } = string.Empty;

    public string Nombre { get; private set; } = string.Empty;

    /// <summary>Norma, artículo y apartado que lo exige, o el convenio o la práctica que lo propone (N3).</summary>
    public string Fundamento { get; private set; } = string.Empty;

    public NivelExigencia Nivel { get; private set; }

    public bool Activo { get; private set; } = true;

    /// <summary>
    /// R-14 (DECISION_LOG 2026-11-14, tanda 8): el requisito existe pero espera revisión legal antes de pedirse. Nace
    /// inactivo y no se reactiva hasta <see cref="ConfirmarRevisionLegal"/>; mientras, ninguna plantilla lo adopta.
    /// </summary>
    public bool PendienteRevisionLegal { get; private set; }

    private RequisitoBase()
    {
    }

    public RequisitoBase(string codigo, string nombre, string fundamento, NivelExigencia nivel, bool pendienteRevisionLegal = false)
    {
        Codigo = ReglasCatalogoBase.ValidarCodigo(codigo, nameof(codigo));
        Nombre = ReglasCatalogoBase.ValidarTexto(nombre, ReglasCatalogoBase.LongitudMaximaNombre, nameof(nombre));
        Fundamento = ReglasCatalogoBase.ValidarTexto(fundamento, ReglasCatalogoBase.LongitudMaximaFundamento, nameof(fundamento));
        Nivel = ReglasCatalogoBase.ValidarEnum(nivel, nameof(nivel));
        PendienteRevisionLegal = pendienteRevisionLegal;
        Activo = !pendienteRevisionLegal;
    }

    public void Retirar() => Activo = false;

    public void Reactivar()
    {
        if (PendienteRevisionLegal)
            throw new InvalidOperationException("Un requisito pendiente de revisión legal (R-14) no se activa hasta confirmarla.");
        Activo = true;
    }

    /// <summary>Deja constancia de la revisión legal. No lo activa: activarlo es otra decisión (<see cref="Reactivar"/>).</summary>
    public void ConfirmarRevisionLegal() => PendienteRevisionLegal = false;
}

/// <summary>
/// Regla de base «riesgo → requisito»: un riesgo validado en el contrato propone este requisito de base. No hay una
/// relación unívoca entre riesgo y requisito, así que es de muchos a muchos: un riesgo propone varios requisitos y un
/// requisito lo proponen varios riesgos, pero cada par una sola vez. El Tenant TCE decide después en su plantilla qué
/// adopta (CA-1, capa 2); la regla de base sola no exige nada.
/// </summary>
public sealed class ReglaRiesgoRequisito : Entity
{
    public Guid RiesgoId { get; private set; }

    public Guid RequisitoId { get; private set; }

    private ReglaRiesgoRequisito()
    {
    }

    public ReglaRiesgoRequisito(RiesgoCatalogo riesgo, RequisitoBase requisito)
    {
        ArgumentNullException.ThrowIfNull(riesgo);
        ArgumentNullException.ThrowIfNull(requisito);
        RiesgoId = riesgo.Id;
        RequisitoId = requisito.Id;
    }
}

/// <summary>
/// Regla de base «puesto → requisito» (IN-43, D-5): el puesto declarado en el perfil del Trabajador propone este
/// requisito de base, que se suma a los del contrato de acceso (D-3). Como <see cref="ReglaRiesgoRequisito"/>, es de
/// muchos a muchos con cada par una sola vez, y la regla de base sola no exige nada: lo que se pide lo decide la
/// plantilla del Tenant TCE.
/// </summary>
public sealed class ReglaPuestoRequisito : Entity
{
    public Guid PuestoId { get; private set; }

    public Guid RequisitoId { get; private set; }

    private ReglaPuestoRequisito()
    {
    }

    public ReglaPuestoRequisito(PuestoCatalogo puesto, RequisitoBase requisito)
    {
        ArgumentNullException.ThrowIfNull(puesto);
        ArgumentNullException.ThrowIfNull(requisito);
        PuestoId = puesto.Id;
        RequisitoId = requisito.Id;
    }
}
