namespace CaeManager.Domain.Documentos;

/// <summary>La base rechazó la edición de un original que ya respalda una evidencia aceptada.</summary>
public sealed class DocumentoValidadoException(Exception causa)
    : InvalidOperationException("Este documento se está usando en un requerimiento.", causa);
