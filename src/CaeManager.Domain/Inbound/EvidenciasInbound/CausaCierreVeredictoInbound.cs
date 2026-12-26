namespace CaeManager.Domain.Inbound.EvidenciasInbound;

/// <summary>Por qué no se pudo aplicar un veredicto que una persona cierra a mano.</summary>
public enum CausaCierreVeredictoInbound
{
    /// <summary>Ya no podía aplicarse nunca.</summary>
    Definitiva,

    /// <summary>La autorización de lectura no estaba vigente.</summary>
    SinAutorizacion,

    /// <summary>El archivo no se pudo leer o copiar.</summary>
    SinArchivo
}
