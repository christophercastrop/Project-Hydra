using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Cuánto dura un «No apto» que hoy nadie pide, en todas las combinaciones de lo que se pidió, comparado con una regla escrita aparte.
/// Un requisito sin fecha (no consta que llegara a pedirse) no hace caducar antes un «No apto», y nada de lo que bloqueaba contándolo
/// deja de bloquear.
/// </summary>
public sealed partial class EvaluadorAptitudInboundTests
{
    private enum Pedido { Nunca, Antes, Despues, SinFecha }

    private enum Equivalencia { Ninguna, Vigente, Retirada }

    /// <summary>El certificado en un contrato: el requisito que lo pide y otro, siempre con fecha, que solo lo acepta como equivalente.</summary>
    private sealed record Peticion(
        Pedido Requisito, int? Meses, Equivalencia Otro, bool Retirado = false, int? OtroSinFechaDe = null);

    private sealed record Situacion(
        int MesesDelNoApto, int? VenceElPapelEn, Peticion Origen, Peticion Propio, bool HayApto, int? VenceElAptoEn);

    // El requisito acaba antes que el equivalente en el contrato de origen, y el mismo día en el propio.
    private const int MesesDelEquivalente = 12, FinDelRequisito = -7, FinDelOtroEnOrigen = -1, FinDelOtroEnElPropio = -7;

    private static IEnumerable<Situacion> Situaciones()
    {
        Peticion[] peticiones =
        [
            .. from equivalencia in Enum.GetValues<Equivalencia>()
               from requisito in new Peticion[]
               {
                   new(Pedido.Nunca, null, equivalencia), new(Pedido.Antes, 6, equivalencia), new(Pedido.Antes, 24, equivalencia),
                   new(Pedido.Despues, 6, equivalencia), new(Pedido.SinFecha, 6, equivalencia),
                   new(Pedido.SinFecha, 24, equivalencia), new(Pedido.SinFecha, null, equivalencia),
                   new(Pedido.Antes, 24, equivalencia, Retirado: true), new(Pedido.SinFecha, 24, equivalencia, Retirado: true),
                   new(Pedido.SinFecha, 6, equivalencia, OtroSinFechaDe: 24),
               }
               select requisito,
        ];
        return from meses in new[] { 5, 8, 13 }
               from papel in new int?[] { null, -1, 1 }
               from origen in peticiones
               from propio in peticiones
               from apto in new (bool, int?)[] { (false, null), (true, null), (true, -1), (true, 1) }
               select new Situacion(meses, papel, origen, propio, apto.Item1, apto.Item2);
    }

    /// <summary>
    /// La regla: bloquea lo que bloquearía contando los requisitos sin fecha y, además, lo que bloquearía si no existieran. En lo
    /// segundo basta también el «Apto» que lo levante contándolos.
    /// </summary>
    private static bool DebeBloquear(Situacion s) =>
        BloqueaContandoLosSinFecha(s) || Sigue(s, Mide(s, false)) && !LoLevanta(s, Mide(s, false)) && !LoLevanta(s, Mide(s, true));

    /// <summary>Lo que bloqueaba antes de distinguirlos: nada de esto puede dejar de bloquear.</summary>
    private static bool BloqueaContandoLosSinFecha(Situacion s) => Sigue(s, Mide(s, true)) && !LoLevanta(s, Mide(s, true));

    /// <summary>
    /// Los plazos en meses que cuentan (nulo, sin vencimiento): los del contrato de origen el último día en que lo pidió; si ninguno,
    /// los del propio. Vacío, cuenta la fecha del papel. Nulo, no cuenta: solo valía por una equivalencia ya retirada.
    /// </summary>
    private static List<int?>? Mide(Situacion s, bool contandoLosSinFecha)
    {
        var plazos = Plazos(s.Origen, FinDelOtroEnOrigen);
        if (plazos.Count == 0)
            plazos = Plazos(s.Propio, FinDelOtroEnElPropio);
        return plazos.Count == 0 && (s.Origen.Otro == Equivalencia.Retirada || s.Propio.Otro == Equivalencia.Retirada) ? null : plazos;

        List<int?> Plazos(Peticion peticion, int finDelOtro)
        {
            var constan = new List<(int Fin, int? Meses)>();
            if (peticion is { Requisito: Pedido.Antes, Retirado: false })
                constan.Add((FinDelRequisito, peticion.Meses));
            if (peticion.Otro == Equivalencia.Vigente)
                constan.Add((finDelOtro, MesesDelEquivalente));
            var ultimo = constan.Select(c => c.Fin).DefaultIfEmpty(int.MinValue).Max();
            var cuentan = constan.Where(c => c.Fin == ultimo).Select(c => c.Meses).ToList();
            // De uno retirado no se sabe cuándo dejó de pedirse: se suma siempre. Uno sin fecha, si no acabó antes que los que constan.
            if (peticion is { Requisito: Pedido.Antes, Retirado: true })
                cuentan.Add(peticion.Meses);
            if (contandoLosSinFecha && peticion.Requisito == Pedido.SinFecha && (peticion.Retirado || FinDelRequisito >= ultimo))
            {
                cuentan.Add(peticion.Meses);
                if (peticion.OtroSinFechaDe is { } meses)
                    cuentan.Add(meses);
            }

            return cuentan;
        }
    }

    private static bool Sigue(Situacion s, List<int?>? plazos) =>
        EnAlguno(plazos, p => Vigente(p, HoyDelCentro.AddMonths(-s.MesesDelNoApto), s.VenceElPapelEn));

    // El «Apto» es de hace tres meses y tiene que valer con todos los plazos. Si solo cuenta la fecha del papel, tiene que traerla.
    private static bool LoLevanta(Situacion s, List<int?>? plazos) =>
        s.HayApto && plazos is not null && (plazos.Count == 0
            ? s.VenceElAptoEn > 0
            : plazos.All(p => Vigente(p, HoyDelCentro.AddMonths(-3), s.VenceElAptoEn)));

    private static bool EnAlguno(List<int?>? plazos, Func<int?, bool> vigente) =>
        plazos is not null && (plazos.Count == 0 ? vigente(null) : plazos.Any(vigente));

    private static bool Vigente(int? meses, DateOnly emision, int? venceElPapelEn) =>
        venceElPapelEn is not < 0 && (meses is not { } m || emision.AddMonths(m) >= HoyDelCentro);

    [Fact]
    public async Task El_No_apto_que_nadie_pide_dura_lo_que_dice_la_regla_en_todas_las_combinaciones()
    {
        var fallos = new List<string>();
        var dejanDeBloquear = new List<string>();
        var bloquean = 0;
        var total = 0;
        // Una persona por situación en los mismos dos contratos: lo que cambia entre ellas es el papel y el «Apto».
        foreach (var mismosContratos in Situaciones().GroupBy(s => (s.Origen, s.Propio)))
        {
            var situaciones = mismosContratos.ToList();
            var resultados = await new EvaluadorAptitudInboundTests().BloqueanAsync(situaciones);
            foreach (var (situacion, bloquea) in situaciones.Zip(resultados))
            {
                total++;
                var esperado = DebeBloquear(situacion);
                bloquean += esperado ? 1 : 0;
                if (!bloquea && BloqueaContandoLosSinFecha(situacion))
                    dejanDeBloquear.Add($"{situacion}");
                if (bloquea != esperado)
                    fallos.Add($"{(esperado ? "debe bloquear" : "no debe bloquear")}: {situacion}");
            }
        }

        (total, bloquean).Should().Match<(int, int)>(x => x.Item2 > 0 && x.Item2 < x.Item1, "la regla distingue");
        dejanDeBloquear.Should().BeEmpty("nada de lo que bloqueaba contando los requisitos sin fecha puede dejar entrar");
        fallos.Should().BeEmpty();
    }

    [Theory]
    [InlineData("no se pidió", EstadoAptitudInbound.Apto)]
    [InlineData("no consta", EstadoAptitudInbound.NoApto)]
    [InlineData("se pidió", EstadoAptitudInbound.NoApto)]
    public async Task El_No_aplica_del_certificado_equivalente_solo_vale_si_consta_que_no_se_pidio_el_propio(
        string caso, EstadoAptitudInbound esperado)
    {
        var primero = new DateOnly(2026, 11, 1);
        var delCentro = PlantillaRequisitos.ParaCentro(_centro);
        Requisito(delCentro, _formacion, ModoVigenciaRequisito.Fija, 12);
        _plantillas.Plantillas.Clear();
        _plantillas.Plantillas.Add(delCentro);
        var otro = OtroContratoDelCentro();
        var certificado = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador,
            GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        var pedido = Requisito(EnActividad(otro, "vigente", cerradaEl: null), certificado, ModoVigenciaRequisito.Fija, 12);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(_aptitud, pedido));
        Requisito(EnActividad(otro, "cerrada", HoyDelCentro.AddDays(-7)), _aptitud, ModoVigenciaRequisito.Fija, 12)
            .AnadidoEl(caso == "se pidió" ? new DateOnly(2026, 1, 1) : HoyDelCentro, conocida: caso != "no consta");
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            otro.Id, pedido, _persona, "No entra en zona de riesgo", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(), _usuario,
            primero, null, primero));
        Dar(_persona, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1));
        Dar(_persona, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1), contrato: otro);
        Dar(_persona, "Pilar Sanjuán", _aptitud, HoyDelCentro.AddMonths(-2), ConclusionAptitud.NoApto, otro);

        (await Evaluar(_persona)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);

        PlantillaRequisitos EnActividad(ContratoAcceso contrato, string clave, DateOnly? cerradaEl)
        {
            var catalogo = new ActividadCatalogo(clave, clave);
            var plantilla = PlantillaRequisitos.ParaActividad(catalogo);
            _plantillas.Plantillas.Add(plantilla);
            var actividad = ActividadContrato.Anadir(contrato, catalogo, _usuario, primero, primero);
            _contratos.ListaActividades.Add(actividad);
            if (cerradaEl is { } dia)
                actividad.Cerrar(contrato, dia, "Fin de los trabajos", _usuario, dia.ToDateTime(new TimeOnly(9, 0), DateTimeKind.Utc));
            return plantilla;
        }
    }

    private async Task<List<bool>> BloqueanAsync(IReadOnlyList<Situacion> situaciones)
    {
        var delCentro = PlantillaRequisitos.ParaCentro(_centro);
        Requisito(delCentro, _formacion, ModoVigenciaRequisito.Fija, 12);
        _plantillas.Plantillas.Clear();
        _plantillas.Plantillas.Add(delCentro);
        var otro = OtroContratoDelCentro();
        Pedir(otro, situaciones[0].Origen, "origen", FinDelOtroEnOrigen);
        Pedir(_contrato, situaciones[0].Propio, "propio", FinDelOtroEnElPropio);
        var personas = situaciones.Select(_ => Guid.NewGuid()).ToList();
        foreach (var (s, persona) in situaciones.Zip(personas))
        {
            Dar(persona, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1));
            Dar(persona, "Pilar Sanjuán", _aptitud, HoyDelCentro.AddMonths(-s.MesesDelNoApto), ConclusionAptitud.NoApto, otro,
                venc: Dia(s.VenceElPapelEn));
            if (s.HayApto)
                Dar(persona, "Pilar Sanjuán", _aptitud, HoyDelCentro.AddMonths(-3), ConclusionAptitud.Apto, otro, venc: Dia(s.VenceElAptoEn));
        }

        otro.Suspender();

        var estados = (await Evaluar(null)).Trabajadores.ToDictionary(t => t.Dto.TrabajadorId, t => t.Dto.Estado);
        estados.Values.Should().OnlyContain(e => e == EstadoAptitudInbound.Apto || e == EstadoAptitudInbound.NoApto);
        return personas.Select(p => estados[p] == EstadoAptitudInbound.NoApto).ToList();

        static DateOnly? Dia(int? dias) => dias is { } d ? HoyDelCentro.AddDays(d) : null;

        void Pedir(ContratoAcceso contrato, Peticion peticion, string clave, int finDelOtro)
        {
            if (peticion.Requisito != Pedido.Nunca)
            {
                var requisito = EnActividad(contrato, $"{clave}-requisito", _aptitud, peticion.Meses, FinDelRequisito).AnadidoEl(
                    peticion.Requisito == Pedido.Antes ? new DateOnly(2026, 1, 1) : HoyDelCentro,
                    conocida: peticion.Requisito != Pedido.SinFecha);
                if (peticion.Retirado)
                    _plantillas.Plantillas.Single(p => p.Requisitos.Contains(requisito)).RetirarRequisito(requisito.Id);
            }

            if (peticion.OtroSinFechaDe is { } meses)
                EnActividad(contrato, $"{clave}-segundo", _aptitud, meses, FinDelRequisito).AnadidoEl(HoyDelCentro, conocida: false);

            if (peticion.Otro == Equivalencia.Ninguna)
                return;
            var otroTipo = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador,
                GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
            var equivalencia = EquivalenciaDocumental.Crear(_aptitud,
                EnActividad(contrato, $"{clave}-otro", otroTipo, MesesDelEquivalente, finDelOtro).AnadidoEl(new DateOnly(2026, 1, 1)));
            typeof(CaeManager.Domain.Common.EntidadBase).GetProperty("CreadoEnUtc")!
                .SetValue(equivalencia, new DateTime(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc));
            if (peticion.Otro == Equivalencia.Retirada)
                equivalencia.Retirar();
            _plantillasConsulta.Equivalencias.Add(equivalencia);
        }

        RequisitoPlantilla EnActividad(ContratoAcceso contrato, string clave, TipoDocumento tipo, int? meses, int fin)
        {
            var catalogo = new ActividadCatalogo(clave, clave);
            var plantilla = PlantillaRequisitos.ParaActividad(catalogo);
            _plantillas.Plantillas.Add(plantilla);
            var actividad = ActividadContrato.Anadir(contrato, catalogo, _usuario, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 1));
            _contratos.ListaActividades.Add(actividad);
            var requisito = Requisito(plantilla, tipo, meses is null ? ModoVigenciaRequisito.SinVencimiento : ModoVigenciaRequisito.Fija, meses);
            actividad.Cerrar(contrato, HoyDelCentro.AddDays(fin), "Fin de los trabajos", _usuario,
                HoyDelCentro.AddDays(fin).ToDateTime(new TimeOnly(9, 0), DateTimeKind.Utc));
            return requisito;
        }
    }
}
