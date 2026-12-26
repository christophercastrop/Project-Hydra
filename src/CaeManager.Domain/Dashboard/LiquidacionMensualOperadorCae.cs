using CaeManager.Domain.Common;

namespace CaeManager.Domain.Dashboard;

/// <summary>
/// Lo liquidado por un concepto: las unidades y la tarifa con que se valoraron. Sin dato se queda en null, nunca en cero:
/// <see cref="Unidades"/> si la medición del mes no lo lleva y el resto si no había tarifa.
/// </summary>
public record ConceptoLiquidadoOperadorCae
{
    public int? Unidades { get; private init; }
    public decimal? PrecioUnitario { get; private init; }
    public string? MonedaIso { get; private init; }

    /// <summary>Si la tarifa cobraba el concepto. Desactivado, el importe es cero y las unidades se conservan.</summary>
    public bool? CobroActivo { get; private init; }

    public decimal? Importe => Unidades is { } u && PrecioUnitario is { } p && CobroActivo is { } activo ? (activo ? u * p : 0m) : null;

    private ConceptoLiquidadoOperadorCae() { }

    public static ConceptoLiquidadoOperadorCae SinTarifa(int? unidades) => new() { Unidades = NoNegativas(unidades) };

    public static ConceptoLiquidadoOperadorCae ConTarifa(int? unidades, decimal precioUnitario, string monedaIso, bool cobroActivo)
    {
        if (precioUnitario < 0)
            throw new ArgumentException("El precio unitario no puede ser negativo.", nameof(precioUnitario));
        if (monedaIso is not { Length: TarifaOperadorCae.LongitudMonedaIso })
            throw new ArgumentException("La moneda debe ser un código ISO de 3 caracteres (p. ej. EUR).", nameof(monedaIso));
        return new() { Unidades = NoNegativas(unidades), PrecioUnitario = precioUnitario, MonedaIso = monedaIso, CobroActivo = cobroActivo };
    }

    private static int? NoNegativas(int? unidades) =>
        unidades is < 0 ? throw new ArgumentException("Las unidades no pueden ser negativas.", nameof(unidades)) : unidades;
}

/// <summary>
/// La liquidación de un Tenant beneficiario (<see cref="PropietarioTenantId"/>) para un mes cerrado, guardada por el Operador
/// CAE externo que lo gestionó (<see cref="EntidadConTenant.TenantId"/>, el Tenant propietario de la fila). Conserva las
/// unidades y los precios con que se valoró, para que el Operador siga teniendo su liquidación cuando la gestión termina y ya
/// no alcanza los datos del Tenant beneficiario (decisión de Chris, 2026-12-26).
///
/// <para>
/// <b>Solo agregados</b>: ni Trabajadores ni Clientes empresariales ni Centros. La escribe el cierre mensual y no se modifica
/// ni se borra (salvo en la retirada de uno de los dos Tenants); volver a cerrar el mes añade otra con el
/// <see cref="Numero"/> siguiente, y vale la última.
/// </para>
/// </summary>
public class LiquidacionMensualOperadorCae : EntidadConTenant
{
    public Guid PropietarioTenantId { get; private set; }

    /// <summary>El nombre del Tenant beneficiario al guardar la liquidación.</summary>
    public string PropietarioTenantNombre { get; private set; } = string.Empty;

    public int Anyo { get; private set; }
    public int Mes { get; private set; }

    /// <summary>1 en el primer cierre del mes; uno más por cada cierre posterior.</summary>
    public int Numero { get; private set; }

    public ConceptoLiquidadoOperadorCae VisitasTrabajadorExtranjero { get; private set; } = null!;
    public ConceptoLiquidadoOperadorCae CentrosNuevos { get; private set; } = null!;
    public ConceptoLiquidadoOperadorCae ObrasNuevas { get; private set; } = null!;

    /// <summary>Gestiones completadas en el mes; null si la medición no las lleva.</summary>
    public int? Gestiones { get; private set; }

    /// <summary>Si la gestión cubrió el mes entero; si no, las unidades son solo las de los días en vigor.</summary>
    public bool MesCompleto { get; private set; }

    /// <summary>Si el cierre del mes del que sale es una reconstrucción estimada.</summary>
    public bool Estimada { get; private set; }

    /// <summary>El instante del cierre del mes, con cuya tarifa se valoró. Identifica el cierre del que sale la liquidación.</summary>
    public DateTime ValoradaEnUtc { get; private set; }

    public DateTime RegistradaEnUtc { get; private set; }

    /// <summary>Se guardó después del mes siguiente al liquidado: las unidades de un mes no completo se contaron más tarde.</summary>
    public bool Reconstruida { get; private set; }

    private LiquidacionMensualOperadorCae() { }

    public static LiquidacionMensualOperadorCae Registrar(
        Guid propietarioTenantId, string propietarioTenantNombre, int anyo, int mes, int numero,
        ConceptoLiquidadoOperadorCae visitasTrabajadorExtranjero, ConceptoLiquidadoOperadorCae centrosNuevos,
        ConceptoLiquidadoOperadorCae obrasNuevas, int? gestiones, bool mesCompleto, bool estimada, DateTime valoradaEnUtc, DateTime ahoraUtc)
    {
        if (propietarioTenantId == Guid.Empty)
            throw new ArgumentException("La liquidación es de un Tenant beneficiario.", nameof(propietarioTenantId));
        ArgumentException.ThrowIfNullOrWhiteSpace(propietarioTenantNombre);
        if (anyo is < 2000 or > 9998 || mes is < 1 or > 12)
            throw new ArgumentException("Mes de liquidación no válido.", nameof(mes));
        if (numero < 1)
            throw new ArgumentException("Las liquidaciones de un mes se numeran desde 1.", nameof(numero));
        if (gestiones is < 0)
            throw new ArgumentException("Las gestiones no pueden ser negativas.", nameof(gestiones));
        if (valoradaEnUtc.Kind != DateTimeKind.Utc || ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("La liquidación se fecha en UTC.", nameof(ahoraUtc));
        var primerDia = new DateOnly(anyo, mes, 1);
        if (valoradaEnUtc < DiaDeNegocio.InicioEnUtc(primerDia.AddMonths(1)) || ahoraUtc < valoradaEnUtc)
            throw new ArgumentException("Solo se liquidan meses cerrados.", nameof(valoradaEnUtc));

        return new LiquidacionMensualOperadorCae
        {
            PropietarioTenantId = propietarioTenantId,
            PropietarioTenantNombre = propietarioTenantNombre,
            Anyo = anyo,
            Mes = mes,
            Numero = numero,
            VisitasTrabajadorExtranjero = visitasTrabajadorExtranjero,
            CentrosNuevos = centrosNuevos,
            ObrasNuevas = obrasNuevas,
            Gestiones = gestiones,
            MesCompleto = mesCompleto,
            Estimada = estimada,
            ValoradaEnUtc = valoradaEnUtc,
            RegistradaEnUtc = ahoraUtc,
            Reconstruida = ahoraUtc >= DiaDeNegocio.InicioEnUtc(primerDia.AddMonths(2)),
        };
    }
}
