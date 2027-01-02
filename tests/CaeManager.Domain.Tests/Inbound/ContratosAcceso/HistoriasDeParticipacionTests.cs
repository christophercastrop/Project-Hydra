using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.ContratosAcceso;

public sealed class HistoriasDeParticipacionTests
{
    [Theory]
    [InlineData(24111)]
    [InlineData(24112)]
    [InlineData(24113)]
    public void Historias_de_contrato_y_participacion_con_reingresos_y_cierre(int semilla)
    {
        var azar = new Random(semilla);
        var inicio = new DateOnly(2028, 2, 20);
        var empresa = Guid.NewGuid();
        var tenantTec = Guid.NewGuid();
        var usuario = Guid.NewGuid();
        var fin = inicio.AddDays(azar.Next(5, 12));
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), empresa, inicio, fin, null);
        contrato.VincularTenantContratista(tenantTec);
        var inicial = contrato.Participaciones.Single();
        ParticipacionContratoAcceso? activa = inicial;
        // Otra Empresa contratista asegura la continuidad durante los huecos de la primera.
        contrato.AnadirParticipacion(Guid.NewGuid(), inicio);

        var dias = Enumerable.Range(-1, 62).Select(inicio.AddDays).ToArray();
        var consultas = dias.ToDictionary(d => d, d => ContratoAcceso.EstaVigenteEn(d).Compile());
        var calendario = dias.Where(d => d >= inicio).ToDictionary(d => d, _ => inicial.Id);
        var altas = new HashSet<Guid> { inicial.Id };
        var alta = inicio;
        var suspendido = false;
        var paso = 0;
        Comprobar("alta inicial");
        for (paso = 1; paso <= 40; paso++)
        {
            var hoy = inicio.AddDays(paso);
            var instante = hoy.ToDateTime(new TimeOnly(10, 0), DateTimeKind.Utc);
            var contexto = $"semilla {semilla}, paso {paso}";
            if (hoy > fin)
            {
                fin = hoy.AddDays(azar.Next(2, 10));
                contrato.Renovar(fin, usuario, instante);
                Comprobar("renovación");
            }

            if (azar.Next(4) == 0)
            {
                if (suspendido)
                    contrato.Reanudar();
                else
                    contrato.Suspender();
                suspendido = !suspendido;
                Comprobar(suspendido ? "suspensión" : "reanudación");
            }

            if (activa is null)
            {
                alta = hoy.AddDays(azar.Next(Math.Min(4, fin.DayNumber - hoy.DayNumber + 1)));
                activa = contrato.AnadirParticipacion(empresa, alta, TratamientoRequisitosReingreso.Conservar, usuario, instante);
                altas.Add(activa.Id).Should().BeTrue(contexto);
                foreach (var dia in dias.Where(d => d >= alta))
                    calendario.Add(dia, activa.Id);
                Comprobar("reingreso");
            }
            else if (azar.Next(2) == 0)
            {
                if (hoy < alta)
                {
                    contrato.AnularParticipacionPorId(activa.Id, usuario, instante);
                    activa.Estado.Should().Be(EstadoParticipacionContrato.Anulada, contexto);
                    activa.FechaRetirada.Should().BeNull(contexto);
                }
                else
                {
                    contrato.RetirarParticipacionPorId(activa.Id, hoy, usuario, instante);
                    activa.Estado.Should().Be(EstadoParticipacionContrato.Retirada, contexto);
                    activa.FechaRetirada.Should().Be(hoy, contexto);
                }
                foreach (var dia in dias.Where(d => d >= hoy))
                    calendario.Remove(dia);
                activa = null;
                Comprobar(hoy < alta ? "anulación" : "retirada");

                if (hoy >= alta)
                {
                    var solapar = () => contrato.AnadirParticipacion(
                        empresa, hoy, TratamientoRequisitosReingreso.Conservar, usuario, instante);
                    solapar.Should().Throw<ArgumentException>(contexto).WithParameterName("fechaAlta");
                    Comprobar("reingreso rechazado el día de la retirada");
                }
            }
        }

        var cierre = inicio.AddDays(azar.Next(35, 46));
        contrato.Finalizar(cierre, inicio.AddDays(41));
        Comprobar("cierre real", cierre);

        void Comprobar(string accion, DateOnly? cierreReal = null)
        {
            var participaciones = contrato.Participaciones.Where(p => p.EmpresaContratistaId == empresa).ToList();
            participaciones.Select(p => p.Id).Should().BeEquivalentTo(altas, $"semilla {semilla}, paso {paso}, {accion}");
            var contratados = Enumerable.Range(0, fin.DayNumber - inicio.DayNumber + 1).Select(inicio.AddDays).ToHashSet();
            if (cierreReal is { } ultimo)
                contratados.RemoveWhere(d => d > ultimo);
            if (suspendido)
                contratados.Clear();
            foreach (var dia in dias)
            {
                var contexto = $"semilla {semilla}, paso {paso}, {accion}, día {dia:yyyy-MM-dd}";
                var vigente = contratados.Contains(dia);
                contrato.VigenteEn(dia).Should().Be(vigente, contexto);
                consultas[dia](contrato).Should().Be(vigente, contexto);

                // La Participación mantiene su propio calendario aunque se suspenda o cierre el contrato.
                Guid? esperada = calendario.TryGetValue(dia, out var id) ? id : null;
                var encontrada = contrato.ParticipacionVigenteDe(tenantTec, dia);
                (encontrada?.Id).Should().Be(esperada, contexto);
                foreach (var participacion in participaciones)
                    participacion.VigenteEn(dia).Should().Be(participacion.Id == esperada, contexto);
            }
        }
    }

    [Theory]
    [InlineData(24114)]
    [InlineData(24115)]
    public void Historias_de_contrato_general_con_periodos_propios_y_compartidos(int semilla)
    {
        var azar = new Random(semilla);
        var usuario = Guid.NewGuid();
        var inicio = new DateOnly(2028, 2, 1);
        var fin = inicio.AddDays(28);
        var general = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, fin, null, general: true);
        var filas = new List<(ContratoAcceso Contrato, DateOnly Desde, DateOnly? FinPropio)> { (general, inicio, null) };

        for (var paso = 0; paso < 25; paso++)
        {
            var contexto = $"semilla {semilla}, paso {paso}";
            var referencia = filas[azar.Next(filas.Count)].Contrato;
            if (paso > 0 && azar.Next(3) == 0)
            {
                var instante = inicio.AddDays(paso).ToDateTime(new TimeOnly(10, 0), DateTimeKind.Utc);
                fin = fin.AddDays(azar.Next(1, 15));
                referencia.Renovar(fin, usuario, instante);
                foreach (var fila in filas.Where(f => f.Contrato != referencia))
                    fila.Contrato.AdoptarTerminosDelGeneral(referencia, OrigenCambioVigencia.Renovacion, usuario, instante)
                        .Should().BeTrue(contexto);
            }
            else
            {
                var desde = inicio.AddDays(azar.Next(fin.DayNumber - inicio.DayNumber + 1));
                var hasta = desde.AddDays(azar.Next(fin.DayNumber - desde.DayNumber + 1));
                var propio = paso == 0 || azar.Next(2) == 0;
                if (paso == 0)
                    desde = hasta = fin;
                var periodo = propio ? new PeriodoEnGeneral(desde, hasta) : null;
                var nueva = ContratoAcceso.CrearEnGeneral(referencia, Guid.NewGuid(), null, periodo: periodo);
                filas.Add((nueva, propio ? desde : inicio, propio ? hasta : null));
            }

            foreach (var (contrato, desde, finPropio) in filas)
            {
                var hasta = finPropio ?? fin;
                contrato.InicioComun.Should().Be(inicio, contexto);
                contrato.FinComun.Should().Be(fin, contexto);
                contrato.Participaciones.Single().FechaAlta.Should().Be(desde, contexto);
                contrato.VigenteEn(desde.AddDays(-1)).Should().BeFalse(contexto);
                contrato.VigenteEn(desde).Should().BeTrue(contexto);
                contrato.VigenteEn(hasta).Should().BeTrue(contexto);
                contrato.VigenteEn(hasta.AddDays(1)).Should().BeFalse(contexto);
            }
        }
    }
}
