using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Domain.Inbound.Cumplimiento;

/// <summary>Fin de cobertura observado en el Tenant TCE. El fin y el inicio de cobertura son inclusivos.</summary>
public sealed class VigenciaCumplimientoInbound : EntidadConTenant
{
    public Guid ContratoAccesoId { get; private set; }
    public int Revision { get; private set; }
    public DateOnly FechaEfecto { get; private set; }
    public DateOnly? FechaFin { get; private set; }
    public DateOnly InicioCobertura { get; private set; }

    private VigenciaCumplimientoInbound() { }

    public bool Cubre(DateOnly dia) =>
        FechaEfecto <= dia && InicioCobertura <= dia && (FechaFin is null || dia <= FechaFin);

    public static VigenciaCumplimientoInbound? Observar(ContratoAcceso contrato, DateOnly hoy,
        VigenciaCumplimientoInbound? ultima, VigenciaCumplimientoInbound? alEntrarEnElDia)
    {
        // La suspensión corta la cobertura desde hoy sin modificar el fin pactado.
        // Las observaciones posteriores no desplazan el corte mientras siga suspendido.
        var finObservado = contrato.FechaFin;
        if (contrato.Estado == EstadoContratoAcceso.Suspendido)
        {
            var corte = hoy.AddDays(-1);
            if (ultima?.FechaFin is { } previo && previo < corte)
                corte = previo;
            if (finObservado is null || finObservado > corte)
                finObservado = corte;
        }

        if (ultima is not null)
        {
            if (ultima.ContratoAccesoId != contrato.Id || ultima.FechaEfecto > hoy)
                throw new InvalidOperationException("La vigencia no corresponde al contrato de acceso o al día de proceso.");
            if (ultima.FechaFin == finObservado)
                return null;
        }

        // Una errata corregida hoy no interrumpe la cobertura con la que terminó ayer.
        var anterior = ultima?.FechaEfecto == hoy ? alEntrarEnElDia : ultima;
        var inicio = anterior?.InicioCobertura ?? contrato.FechaInicio;
        if (anterior?.FechaFin is { } fin && hoy.DayNumber - fin.DayNumber > 1)
            inicio = hoy;

        return new VigenciaCumplimientoInbound
        {
            ContratoAccesoId = contrato.Id,
            Revision = checked((ultima?.Revision ?? 0) + 1),
            FechaEfecto = hoy,
            FechaFin = finObservado,
            InicioCobertura = inicio
        };
    }
}
