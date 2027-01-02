using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Cumplimiento;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.Cumplimiento;

public sealed class HistoriasDeVigenciaTests
{
    [Theory]
    [InlineData(24121)]
    [InlineData(24122)]
    [InlineData(24123)]
    public void Historias_de_vigencia_solo_arrastran_dias_consecutivos_con_cobertura(int semilla)
    {
        var azar = new Random(semilla);
        var usuario = Guid.NewGuid();
        var inicio = new DateOnly(2027, 12, 27);
        var fin = inicio.AddDays(3);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, fin, null);
        var suspendido = false;
        var cubiertos = new HashSet<DateOnly>();
        var revisiones = new List<VigenciaCumplimientoInbound>();
        var finesEsperados = new List<DateOnly?>();
        DateOnly? corte = null;
        var renovaciones = new List<(DateOnly? Anterior, DateOnly? Nuevo)>();

        for (var paso = 0; paso < 90; paso++)
        {
            var hoy = inicio.AddDays(paso);
            var entrada = revisiones.LastOrDefault();
            var cambios = azar.Next(1, 4);
            for (var turno = 0; turno < cambios; turno++)
            {
                var accion = paso == 0 ? 0 : azar.Next(6);
                var instante = hoy.ToDateTime(new TimeOnly(10, turno), DateTimeKind.Utc);
                if (accion == 1)
                {
                    if (suspendido)
                    {
                        contrato.Reanudar();
                        corte = null;
                    }
                    else
                    {
                        contrato.Suspender();
                        // Una renovación durante la suspensión no mueve el corte.
                        corte = hoy > fin ? fin : hoy.AddDays(-1);
                    }
                    suspendido = !suspendido;
                }
                else if (accion == 2 && fin <= hoy.AddDays(2))
                {
                    var nuevo = hoy.AddDays(azar.Next(3, 8));
                    contrato.Renovar(nuevo, usuario, instante);
                    renovaciones.Add((fin, nuevo));
                    fin = nuevo;
                }

                var contexto = $"semilla {semilla}, día {hoy:yyyy-MM-dd}, turno {turno}";
                var finEsperado = corte ?? fin;
                var cambia = finesEsperados.Count == 0 || finesEsperados[^1] != finEsperado;
                if (cambia)
                    finesEsperados.Add(finEsperado);
                var nueva = VigenciaCumplimientoInbound.Observar(contrato, hoy, revisiones.LastOrDefault(), entrada);
                (nueva is not null).Should().Be(cambia, contexto);
                if (nueva is not null)
                {
                    revisiones.Add(nueva);
                    nueva.Revision.Should().Be(finesEsperados.Count, contexto);
                    nueva.FechaEfecto.Should().Be(hoy, contexto);
                    nueva.Cubre(hoy.AddDays(-1)).Should().BeFalse(contexto);
                }

                var actual = revisiones.Last();
                revisiones.Select(v => v.FechaFin).Should().Equal(finesEsperados, contexto);
                VigenciaCumplimientoInbound.Observar(contrato, hoy, actual, entrada).Should().BeNull(contexto);
                var cubre = !suspendido && hoy <= fin;
                actual.Cubre(hoy).Should().Be(cubre, contexto);
                actual.Cubre(fin.AddDays(1)).Should().BeFalse(contexto);
                if (cubre)
                {
                    // Retroceder por el calendario cerrado, sin consultar los límites de las revisiones.
                    var primero = hoy;
                    while (cubiertos.Contains(primero.AddDays(-1)))
                        primero = primero.AddDays(-1);
                    actual.InicioCobertura.Should().Be(primero, contexto);
                    actual.Cubre(fin).Should().BeTrue(contexto);
                }

                contrato.HistorialVigencia.Select(h => (h.FechaFinAnterior, h.FechaFinNueva))
                    .Should().Equal(renovaciones, contexto);
            }

            if (!suspendido && hoy <= fin)
                cubiertos.Add(hoy);
            for (var dia = inicio; dia <= hoy; dia = dia.AddDays(1))
            {
                var foto = revisiones.Last(v => v.FechaEfecto <= dia);
                foto.Cubre(dia).Should().Be(cubiertos.Contains(dia),
                    $"semilla {semilla}, paso {paso}, cobertura histórica del {dia:yyyy-MM-dd}");
            }
        }
    }
}
