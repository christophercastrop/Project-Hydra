namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>CA-17. Después de autorizar el par Tenant y Centro de Trabajo, sin identificar al destinatario fuera del Tenant propietario.</summary>
public static class AmbitoOriginalInbound
{
    public static bool Cubre(AmbitoDocumentoRequisito original, AmbitoDocumentoRequisito pedido) => pedido switch
    {
        AmbitoDocumentoRequisito.GeneralTec => Enum.IsDefined(original),
        AmbitoDocumentoRequisito.EspecificoTce => original is AmbitoDocumentoRequisito.EspecificoTce or AmbitoDocumentoRequisito.EspecificoCentro,
        AmbitoDocumentoRequisito.EspecificoCentro => original == AmbitoDocumentoRequisito.EspecificoCentro,
        _ => false
    };

    public static AmbitoDocumentoRequisito DelContrato(Guid? destinatario, Guid? centro, Guid lector, Guid centroDelContrato)
    {
        if (lector == Guid.Empty || centroDelContrato == Guid.Empty) return default;
        if (destinatario is null && centro is null) return AmbitoDocumentoRequisito.GeneralTec;
        if (destinatario != lector) return default;
        if (centro is null) return AmbitoDocumentoRequisito.EspecificoTce;
        return centro == centroDelContrato ? AmbitoDocumentoRequisito.EspecificoCentro : default;
    }

    public static AmbitoDocumentoRequisito Pedido(string ambito) => ambito switch
    {
        nameof(AmbitoDocumentoRequisito.GeneralTec) => AmbitoDocumentoRequisito.GeneralTec,
        nameof(AmbitoDocumentoRequisito.EspecificoTce) => AmbitoDocumentoRequisito.EspecificoTce,
        nameof(AmbitoDocumentoRequisito.EspecificoCentro) => AmbitoDocumentoRequisito.EspecificoCentro,
        _ => default
    };
}
