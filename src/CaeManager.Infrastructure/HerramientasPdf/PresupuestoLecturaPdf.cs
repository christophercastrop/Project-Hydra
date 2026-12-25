namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// El trabajo que se puede dedicar a decidir si un PDF firmado se conserva. Es uno solo por archivo y lo gastan todos los
/// recorridos: el texto, lo que se descomprime, las tablas, los valores leídos, los campos del formulario y los bytes que
/// cubre cada firma. Se cuenta en bytes o elementos recorridos y no en tiempo, para que el resultado no dependa de la máquina.
/// </summary>
internal sealed class PresupuestoLecturaPdf(long maximo = PresupuestoLecturaPdf.Maximo)
{
    /// <summary>
    /// Un archivo corriente cuesta entre cinco y siete pasos por byte, y con el tamaño mayor que se puede subir queda en la mitad
    /// de esto. Agotarlo son como mucho unos tres segundos.
    /// </summary>
    public const long Maximo = 120_000_000;

    /// <summary>Lo que cuesta un valor además de sus bytes: «[]» ocupa dos y cuesta mucho más que dos de una cadena.</summary>
    public const int PasosPorValor = 8;

    /// <summary>Copiar o resumir un byte cuesta mucho menos que interpretarlo.</summary>
    private const int BytesSinInterpretarPorPaso = 4;

    public long Gastado { get; private set; }

    /// <summary>Se llama antes de hacer el trabajo, o a la vez que avanza.</summary>
    /// <exception cref="PresupuestoLecturaPdfAgotadoException">No queda para tanto: el archivo cuenta como no comprobado.</exception>
    public void Gastar(long pasos)
    {
        Gastado += pasos;
        if (Gastado > maximo)
            throw new PresupuestoLecturaPdfAgotadoException();
    }

    public void GastarSinInterpretar(long bytes) => Gastar(bytes / BytesSinInterpretarPorPaso);
}

internal sealed class PresupuestoLecturaPdfAgotadoException() : Exception("La comprobación del PDF ha agotado su presupuesto de trabajo.");
