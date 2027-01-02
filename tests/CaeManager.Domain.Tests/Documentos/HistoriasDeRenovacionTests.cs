using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Documentos;

public sealed class HistoriasDeRenovacionTests
{
    [Theory]
    [InlineData(24131, 2023, 1, 31, 1)]
    [InlineData(24132, 2024, 1, 31, 1)]
    [InlineData(24133, 2024, 2, 29, 12)]
    [InlineData(24134, 2024, 2, 29, null)]
    public void Historias_de_correcciones_y_renovaciones_con_plazo_del_centro(
        int semilla, int ano, int mes, int dia, int? meses)
    {
        var azar = new Random(semilla);
        var hoy = new DateOnly(ano, mes, dia);
        var trabajador = Guid.NewGuid();
        var tipo = Guid.NewGuid();
        var versiones = new List<Documento>();
        var sustituciones = new List<(Guid Nueva, DateTime Instante)>();
        var anteriores = new List<(DateOnly Emision, DateOnly? Fin, EstadoVigenciaDocumento Estado)>();
        var emision = hoy;
        DateOnly? fin = null;
        var estado = EstadoVigenciaDocumento.SinConfirmar;

        for (var paso = 0; paso < 50; paso++)
        {
            var instante = hoy.ToDateTime(new TimeOnly(10, 0), DateTimeKind.Utc);
            using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(instante));
            var contexto = $"semilla {semilla}, paso {paso}, día {hoy:yyyy-MM-dd}";
            var renovar = paso == 0 || azar.Next(2) == 0;
            if (renovar && paso > 0)
                anteriores.Add((emision, fin, estado));

            emision = renovar ? hoy : hoy.AddDays(-azar.Next(1, 28));
            DateOnly? escrita = paso > 0 && azar.Next(2) == 0 ? emision.AddDays(azar.Next(1, 450)) : null;
            var permanente = meses is null && escrita is null && azar.Next(2) == 0;
            var vigencia = CalculadoraEstadoDocumento.ResolverVigencia(meses.HasValue, meses, emision, escrita, permanente);
            if (paso == 0)
                versiones.Add(Documento.DeTrabajador(trabajador, tipo, emision, vigencia));
            else if (renovar)
            {
                var anterior = versiones[^1];
                var nueva = anterior.NuevoDelMismoTitular(emision, vigencia, null, null, AutorVersionDocumento.Desconocido);
                sustituciones.Add((nueva.Id, instante));
                anterior.SustituirPor(nueva, MotivoSustitucionDocumento.Renovacion, instante);
                versiones.Add(nueva);
                var corregir = () => anterior.CorregirVigencia(emision, vigencia);
                corregir.Should().Throw<InvalidOperationException>(contexto);
            }
            else
                versiones[^1].CorregirVigencia(emision, vigencia);

            var limites = new List<DateOnly>();
            if (meses is { } plazo)
                limites.Add(Aniversario(emision, plazo));
            if (escrita.HasValue)
                limites.Add(escrita.Value);
            fin = limites.Count == 0 ? null : limites.Min();
            estado = fin.HasValue ? EstadoVigenciaDocumento.VenceEnFecha
                : permanente ? EstadoVigenciaDocumento.NoCaduca : EstadoVigenciaDocumento.SinConfirmar;
            var actual = versiones[^1];
            actual.TrabajadorId.Should().Be(trabajador, contexto);
            actual.TipoDocumentoId.Should().Be(tipo, contexto);
            actual.FechaEmision.Should().Be(emision, contexto);
            actual.EstadoVigencia.Should().Be(estado, contexto);
            actual.FechaVencimiento.Should().Be(fin, contexto);
            actual.EstaSustituido.Should().BeFalse(contexto);
            actual.SustituidoPorDocumentoId.Should().BeNull(contexto);
            actual.MotivoSustitucion.Should().BeNull(contexto);
            for (var i = 0; i < anteriores.Count; i++)
            {
                var pasada = versiones[i];
                pasada.EstaSustituido.Should().BeTrue(contexto);
                pasada.SustituidoEnUtc.Should().Be(sustituciones[i].Instante, contexto);
                pasada.MotivoSustitucion.Should().Be(MotivoSustitucionDocumento.Renovacion, contexto);
                versiones[i + 1].Id.Should().Be(sustituciones[i].Nueva, contexto);
                pasada.SustituidoPorDocumentoId.Should().Be(versiones[i + 1].Id, contexto);
                (pasada.FechaEmision, pasada.FechaVencimiento, pasada.EstadoVigencia).Should().Be(anteriores[i], contexto);
            }

            var rojo = azar.Next(1, 8);
            var ambar = azar.Next(8, 30);
            if (fin is { } vence)
            {
                actual.CalcularEstado(vence.AddDays(-ambar - 1), ambar, rojo).Should().Be(EstadoDocumento.Vigente, contexto);
                actual.CalcularEstado(vence.AddDays(-ambar), ambar, rojo).Should().Be(EstadoDocumento.Proximo, contexto);
                actual.CalcularEstado(vence.AddDays(-rojo - 1), ambar, rojo).Should().Be(EstadoDocumento.Proximo, contexto);
                actual.CalcularEstado(vence.AddDays(-rojo), ambar, rojo).Should().Be(EstadoDocumento.Urgente, contexto);
                actual.CalcularEstado(vence, ambar, rojo).Should().Be(EstadoDocumento.Urgente, contexto);
                actual.CalcularEstado(vence.AddDays(1), ambar, rojo).Should().Be(EstadoDocumento.Vencido, contexto);
            }
            else
                actual.CalcularEstado(hoy, ambar, rojo).Should().Be(
                    permanente ? EstadoDocumento.SinCaducidad : EstadoDocumento.SinConfirmar, contexto);

            var periodicidad = azar.Next(1, 7);
            var tolerancia = azar.Next(0, 16);
            var centro = new CondicionesDeAccesoDelCentro(periodicidad, tolerancia);
            var documento = new DocumentoParaAcceso(actual.Vigencia, actual.FechaEmision);
            limites.Add(Aniversario(emision, periodicidad));
            DateOnly? efectivo = permanente ? null : limites.Min();
            ReglaBloqueoDeAcceso.VencimientoEfectivo(documento, periodicidad).Should().Be(efectivo, contexto);
            var hasta = efectivo?.AddDays(tolerancia);
            ReglaBloqueoDeAcceso.ValidoParaAccederHasta(documento, centro).Should().Be(hasta, contexto);
            if (hasta is { } ultimo)
            {
                ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, centro, ultimo).Should().BeTrue(contexto);
                ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, centro, ultimo.AddDays(1)).Should().BeFalse(contexto);
            }
            else
                ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, centro, DateOnly.MaxValue).Should().BeTrue(contexto);
            hoy = hoy.AddDays(azar.Next(1, 100));
        }
    }

    // Construir el mes de destino sin usar AddMonths ni las calculadoras de producción.
    private static DateOnly Aniversario(DateOnly fecha, int meses)
    {
        var indice = fecha.Month - 1 + meses;
        var ano = fecha.Year + indice / 12;
        var mes = indice % 12 + 1;
        return new DateOnly(ano, mes, Math.Min(fecha.Day, DateTime.DaysInMonth(ano, mes)));
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
