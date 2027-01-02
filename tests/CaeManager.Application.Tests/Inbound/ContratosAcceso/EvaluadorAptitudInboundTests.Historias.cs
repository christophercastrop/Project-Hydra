using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public partial class EvaluadorAptitudInboundTests
{
    private enum PasoAptitud { Esperar, DevolverCertificado, NoApto, Apto, RenovarFormacion }

    [Theory]
    [InlineData(24101)]
    [InlineData(24102)]
    [InlineData(24103)]
    public async Task Historias_de_aptitud_segun_los_dias_acreditados_por_formacion_y_salud(int semilla)
    {
        var azar = new Random(semilla);
        var persona = Guid.NewGuid();
        const string nombre = "Pilar Sanjuán Aznar";
        Dar(persona, nombre, _formacion, new DateOnly(2025, 11, 17));
        Dar(persona, nombre, _aptitud, Inicio, ConclusionAptitud.Apto);
        var evaluador = new EvaluadorAptitudInbound(
            _contratos, new EvidenciasQueryContextFalso(_evidencias), _plantillasConsulta, _tipos,
            new AlcanceDatosServiceFalso());

        // El calendario de formación acumula las coberturas. En salud, un No apto
        // descarta todos los aptos anteriores, incluso cuando él mismo caduque.
        var formacion = new HashSet<DateOnly> { Inicio };
        var tolerancia = new HashSet<DateOnly>();
        var salud = new HashSet<DateOnly>();
        var diasConNoApto = new HashSet<DateOnly>();
        var dia = Inicio;
        Anotar(tolerancia, dia.AddDays(1), dia.AddDays(15));
        Anotar(salud, dia, dia.AddYears(1));

        var historia = new List<(int Avance, PasoAptitud Accion, int Plazo)>();
        for (var paso = 0; paso < 50; paso++)
        {
            // Recorrer los dos extremos de la tolerancia antes de mezclar renovaciones y esperas.
            var avance = paso switch
            {
                0 => 0,
                1 or 3 => 1,
                2 => 14,
                _ => azar.Next(1, 100)
            };
            var accion = paso < 4 ? PasoAptitud.Esperar : azar.Next(6) switch
            {
                0 => PasoAptitud.Esperar,
                1 => PasoAptitud.DevolverCertificado,
                2 => PasoAptitud.NoApto,
                3 or 4 => PasoAptitud.Apto,
                _ => PasoAptitud.RenovarFormacion
            };
            var plazo = accion is PasoAptitud.Esperar or PasoAptitud.DevolverCertificado ? 0 : azar.Next(1, 550);
            historia.Add((avance, accion, plazo));
        }

        // Dejar caducar lo anterior y aislar la salud con formación vigente. Un Apto del
        // mismo día no levanta el bloqueo ni acredita cuando vence el No apto.
        historia.AddRange([
            (730, PasoAptitud.RenovarFormacion, 90),
            (1, PasoAptitud.Apto, 60),
            (1, PasoAptitud.DevolverCertificado, 0),
            (1, PasoAptitud.NoApto, 2),
            (0, PasoAptitud.Apto, 60),
            (3, PasoAptitud.Esperar, 0),
            (1, PasoAptitud.NoApto, 30),
            (1, PasoAptitud.Apto, 2),
            (2, PasoAptitud.Esperar, 0),
            (1, PasoAptitud.Esperar, 0)
        ]);

        for (var paso = 0; paso < historia.Count; paso++)
        {
            var (avance, accion, plazo) = historia[paso];
            dia = dia.AddDays(avance);
            var instante = dia.ToDateTime(new TimeOnly(10, 0), DateTimeKind.Utc).AddSeconds(paso);
            using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(instante));
            var procedencia = new EvidenciaInbound.Procedencia(_contrato.Id, _tenantContratista, Guid.NewGuid(), Guid.NewGuid());
            var sujeto = new EvidenciaInbound.Sujeto(persona, nombre, "12345678Z");
            if (accion == PasoAptitud.DevolverCertificado)
            {
                _evidencias.Add(EvidenciaInbound.DevolverCertificado(procedencia, _aptitud.Id, sujeto,
                    dia, null, MotivoDevolucionCertificado.FechaEmision, _usuario, instante));
            }
            else if (accion != PasoAptitud.Esperar)
            {
                ConclusionAptitud? conclusion = accion switch
                {
                    PasoAptitud.NoApto => ConclusionAptitud.NoApto,
                    PasoAptitud.Apto => ConclusionAptitud.Apto,
                    _ => null
                };
                var tipo = conclusion.HasValue ? _aptitud : _formacion;
                var escrito = dia.AddDays(plazo);
                _evidencias.Add(EvidenciaInbound.Registrar(procedencia, tipo.Id, sujeto, dia, escrito,
                    conclusion.HasValue, conclusion, new EvidenciaInbound.ArchivoCopiado("copia.pdf", new string('a', 64)),
                    _usuario, instante));

                var fin = escrito < dia.AddYears(1) ? escrito : dia.AddYears(1);
                if (accion == PasoAptitud.NoApto)
                {
                    diasConNoApto.Add(dia);
                    salud.Clear();
                }
                else if (accion == PasoAptitud.Apto)
                {
                    if (!diasConNoApto.Contains(dia))
                        Anotar(salud, dia, fin);
                }
                else
                {
                    Anotar(formacion, dia, fin);
                    Anotar(tolerancia, fin.AddDays(1), fin.AddDays(15));
                }
            }

            var esperado = (salud.Contains(dia), formacion.Contains(dia), tolerancia.Contains(dia)) switch
            {
                (true, true, _) => EstadoAptitudInbound.Apto,
                (true, false, true) => EstadoAptitudInbound.EnTolerancia,
                _ => EstadoAptitudInbound.NoApto
            };
            var contexto = $"semilla {semilla}, paso {paso}, acción {accion}, día {dia:yyyy-MM-dd}";
            var resultado = await evaluador.EvaluarAsync(_centro, persona, CancellationToken.None);
            var fila = resultado.Trabajadores.Should().ContainSingle(contexto).Which.Dto;
            fila.Estado.Should().Be(esperado, contexto);
        }
    }

    private static void Anotar(HashSet<DateOnly> dias, DateOnly primero, DateOnly ultimo)
    {
        for (var dia = primero; dia <= ultimo; dia = dia.AddDays(1))
            dias.Add(dia);
    }
}
