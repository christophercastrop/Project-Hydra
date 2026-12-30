using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>Los cambios del paso «Requisitos y control»: lo que exige la ley no se quita, y nada se rechaza en silencio.</summary>
public class RequisitosDelAltaTests
{
    private static readonly Guid Ley = Guid.NewGuid();
    private static readonly Guid Propio = Guid.NewGuid();
    private static readonly ContratoAcceso Contrato =
        ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2020, 1, 1), null, null);

    private static RequisitoNoAplicaContratoDto Fila(Guid tipo, NivelExigencia nivel, bool bloquea = true) => new(
        Guid.NewGuid(), Guid.NewGuid(), TipoPlantillaRequisitos.DeCentro, tipo, "Documento", EntidadRequisito.Trabajador,
        TiposContratacion.Todos, OrigenRequisito.PropioTenant, nivel, bloquea, nivel != NivelExigencia.N1, []);

    private static (AplicadorRequisitosDelAlta Aplicador, Mediador Mediador) Crear(params RequisitoNoAplicaContratoDto[] filas)
    {
        var mediador = new Mediador(filas);
        // Ninguno de estos caminos llega a guardar una excepción: usar un repositorio sería un fallo.
        return (new AplicadorRequisitosDelAlta(mediador, null!, null!, null!, TimeProvider.System), mediador);
    }

    private static Task<Result> AplicarAsync(AplicadorRequisitosDelAlta aplicador, RequisitosDelAlta cambios) =>
        aplicador.AplicarAsync(Contrato, cambios, Guid.NewGuid(), CancellationToken.None);

    [Fact]
    public async Task Sin_cambios_no_lee_ni_escribe()
    {
        var (aplicador, mediador) = Crear();

        (await AplicarAsync(aplicador, new RequisitosDelAlta())).EsExitoso.Should().BeTrue();

        mediador.Enviadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Lo_que_exige_la_ley_ni_se_quita_ni_deja_de_ser_obligatorio_aunque_otra_capa_tambien_lo_pida()
    {
        var (aplicador, mediador) = Crear(Fila(Ley, NivelExigencia.N3), Fila(Ley, NivelExigencia.N1));

        var quitar = await AplicarAsync(aplicador, new RequisitosDelAlta { NoExigidos = [new(Ley, "Motivo", "Ana Ruiz")] });
        var aflojar = await AplicarAsync(aplicador, new RequisitosDelAlta { Cambiados = [new(Ley, false)] });

        quitar.Error.Should().Be(AplicadorRequisitosDelAlta.ExigidoPorLey);
        aflojar.Error.Should().Be(AplicadorRequisitosDelAlta.ExigidoPorLey);
        mediador.Enviadas.OfType<CrearAjusteRequisitoContratoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Lo_que_no_se_pide_o_ya_se_pide_o_va_dos_veces_se_rechaza()
    {
        var (aplicador, mediador) = Crear(Fila(Propio, NivelExigencia.N3));
        RequisitosDelAlta[] invalidos =
        [
            new() { NoExigidos = [new(Guid.NewGuid(), "Motivo", "Ana Ruiz")] },
            new() { Cambiados = [new(Guid.NewGuid(), true)] },
            new() { Anadidos = [new(Propio, true)] },
            new() { NoExigidos = [new(Propio, "Motivo", "Ana Ruiz")], Cambiados = [new(Propio, true)] },
        ];

        foreach (var cambios in invalidos)
            (await AplicarAsync(aplicador, cambios)).Error.Should().Be(AplicadorRequisitosDelAlta.SeleccionInvalida);

        mediador.Enviadas.OfType<CrearAjusteRequisitoContratoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task En_un_contrato_que_ya_ha_llegado_a_su_fin_no_se_deja_de_exigir_nada()
    {
        var (aplicador, mediador) = Crear(Fila(Propio, NivelExigencia.N3));
        var vencido = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2020, 1, 1), new DateOnly(2020, 12, 31), null);

        (await aplicador.AplicarAsync(vencido, new RequisitosDelAlta { NoExigidos = [new(Propio, "Motivo", "Ana Ruiz")] }, Guid.NewGuid(), default))
            .EsFallido.Should().BeTrue();

        mediador.Enviadas.Should().BeEmpty();
    }

    [Fact]
    public async Task No_se_deja_de_exigir_hasta_un_dia_anterior_al_inicio_del_contrato()
    {
        var (aplicador, mediador) = Crear(Fila(Propio, NivelExigencia.N3));
        var hoy = DiaDeNegocio.Hoy();
        var futuro = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), hoy.AddDays(30), null, null);

        var resultado = await aplicador.AplicarAsync(
            futuro, new RequisitosDelAlta { NoExigidos = [new(Propio, "Motivo", "Ana Ruiz", hoy.AddDays(10))] }, Guid.NewGuid(), default);

        resultado.Error.Mensaje.Should().Contain("inicio del contrato");
        mediador.Enviadas.OfType<CrearAjusteRequisitoContratoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Un_requisito_de_vehiculo_o_maquina_no_se_cambia_desde_el_alta()
    {
        var (aplicador, mediador) = Crear(Fila(Propio, NivelExigencia.N3) with { Entidad = EntidadRequisito.VehiculoOMaquina });

        (await AplicarAsync(aplicador, new RequisitosDelAlta { Cambiados = [new(Propio, false)] }))
            .Error.Should().Be(AplicadorRequisitosDelAlta.SeleccionInvalida);
        (await AplicarAsync(aplicador, new RequisitosDelAlta { NoExigidos = [new(Propio, "Motivo", "Ana Ruiz")] }))
            .Error.Should().Be(AplicadorRequisitosDelAlta.SeleccionInvalida);

        mediador.Enviadas.OfType<CrearAjusteRequisitoContratoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task La_obligatoriedad_solo_ajusta_las_capas_que_cambian_y_un_anadido_es_solo_de_este_contrato()
    {
        var cambia = Fila(Propio, NivelExigencia.N3);
        var nuevo = Guid.NewGuid();
        var (aplicador, mediador) = Crear(cambia, Fila(Propio, NivelExigencia.N3, bloquea: false));

        (await AplicarAsync(aplicador, new RequisitosDelAlta { Cambiados = [new(Propio, false)], Anadidos = [new(nuevo, true)] }))
            .EsExitoso.Should().BeTrue();

        var ajustes = mediador.Enviadas.OfType<CrearAjusteRequisitoContratoCommand>().ToList();
        ajustes.Should().HaveCount(2).And.OnlyContain(a => a.ContratoAccesoId == Contrato.Id);
        ajustes[0].RequisitoId.Should().Be(cambia.RequisitoId);
        ajustes[1].TipoDocumentoId.Should().Be(nuevo);
        ajustes[1].RequisitoId.Should().BeNull();
    }

    [Fact]
    public async Task Un_ajuste_rechazado_devuelve_su_error_y_no_sigue()
    {
        var (aplicador, mediador) = Crear(Fila(Propio, NivelExigencia.N3));
        mediador.Ajuste = Result.Fallo<Guid>(Error.Crear("Ajuste.Rechazado", "No se puede."));

        var resultado = await AplicarAsync(aplicador, new RequisitosDelAlta { Cambiados = [new(Propio, false)], Anadidos = [new(Guid.NewGuid(), true)] });

        resultado.Error.Codigo.Should().Be("Ajuste.Rechazado");
        mediador.Enviadas.OfType<CrearAjusteRequisitoContratoCommand>().Should().ContainSingle();
    }

    [Theory]
    [InlineData("", "Ana Ruiz", false)]
    [InlineData("Motivo", " ", false)]
    [InlineData("Motivo", "Ana Ruiz", true)]
    public void Dejar_de_exigir_pide_motivo_y_quien_lo_autoriza(string motivo, string autoriza, bool vale) =>
        new RequisitosDelAltaValidator().Validate(new RequisitosDelAlta { NoExigidos = [new(Propio, motivo, autoriza)] }).IsValid.Should().Be(vale);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void La_nota_del_contrato_propio_no_se_copia_al_general(bool primeroGeneral)
    {
        var norte = Guid.NewGuid();
        var sur = Guid.NewGuid();
        var general = Guid.NewGuid();
        var alta = new CrearContratosAccesoCommand(
            new CrearContratoAccesoCommand(Guid.NewGuid(), primeroGeneral ? norte : sur, Guid.NewGuid(),
                new DateOnly(2027, 1, 1), null, "Solo Sur"), [primeroGeneral ? sur : norte])
        {
            PorCentro = new Dictionary<Guid, EleccionDelCentro> { [norte] = new(general), [sur] = new() }
        };
        alta.ParaElCentro(norte).Notas.Should().BeNull();
        alta.ParaElCentro(sur).Notas.Should().Be("Solo Sur");

        var separada = alta with
        {
            PorCentro = new Dictionary<Guid, EleccionDelCentro> { [norte] = new(general) { Notas = "Solo Norte" }, [sur] = new() }
        };
        separada.ParaElCentro(norte).Notas.Should().Be("Solo Norte");
        separada.ParaElCentro(sur).Notas.Should().Be("Solo Sur");
        IdentidadAltaContrato.HuellaDelGrupo(separada).Should().NotBe(IdentidadAltaContrato.HuellaDelGrupo(alta));
    }

    [Fact]
    public void Las_fechas_y_notas_del_primer_Centro_no_se_heredan_y_cambiar_el_periodo_cambia_la_identidad()
    {
        Guid norte = Guid.NewGuid(), sur = Guid.NewGuid();
        var inicio = new DateOnly(2027, 1, 1);
        var primero = new CrearContratoAccesoCommand(Guid.NewGuid(), norte, Guid.NewGuid(), inicio, null, "Norte",
            ContactoNombre: "Ana Ruiz", ContactoCorreo: "ana@example.com")
        {
            ComoContratoGeneral = true,
            Periodo = new(inicio, inicio.AddDays(1))
        };
        var grupo = new CrearContratosAccesoCommand(primero, [sur]);
        grupo.ParaElCentro(norte).Periodo.Should().Be(primero.Periodo);
        grupo.ParaElCentro(sur).Periodo.Should().BeNull();
        grupo.ParaElCentro(sur).Notas.Should().BeNull();
        var modificado = grupo with { Primero = primero with { Periodo = new(inicio, inicio.AddDays(2)) } };
        IdentidadAltaContrato.HuellaDelGrupo(modificado).Should().NotBe(IdentidadAltaContrato.HuellaDelGrupo(grupo));
        var validador = new CrearContratosAccesoCommandValidator();
        validador.Validate(grupo).IsValid.Should().BeTrue();
        validador.Validate(grupo with { PorCentro = new Dictionary<Guid, EleccionDelCentro> { [sur] = null! } })
            .IsValid.Should().BeFalse();
        var larga = new string('x', ContratoAcceso.LongitudMaximaNotas + 1);
        validador.Validate(grupo with { PorCentro = new Dictionary<Guid, EleccionDelCentro> { [sur] = new() { Notas = larga } } })
            .IsValid.Should().BeFalse();
    }

    [Fact]
    public void Varios_Centros_solo_crean_el_general_donde_no_lo_hay_y_cada_uno_lleva_sus_requisitos()
    {
        Guid nuevo = Guid.NewGuid(), conGeneral = Guid.NewGuid(), asignado = Guid.NewGuid(), general = Guid.NewGuid();
        var requisitos = new RequisitosDelAlta { Cambiados = [new(Propio, true)] };
        var alta = new CrearContratosAccesoCommand(
            new CrearContratoAccesoCommand(Guid.NewGuid(), nuevo, Guid.NewGuid(), new DateOnly(2027, 1, 1), null, null) { ComoContratoGeneral = true },
            [conGeneral, asignado])
        {
            PorCentro = new Dictionary<Guid, EleccionDelCentro>
            {
                [nuevo] = new() { Requisitos = requisitos },
                [conGeneral] = new() { YaTieneContratoGeneral = true },
                [asignado] = new(general) { YaTieneContratoGeneral = true },
            },
        };

        alta.ParaElCentro(nuevo).ComoContratoGeneral.Should().BeTrue();
        alta.ParaElCentro(nuevo).Requisitos.Should().BeSameAs(requisitos);
        alta.ParaElCentro(conGeneral).ComoContratoGeneral.Should().BeFalse("un Centro tiene un solo contrato general");
        alta.ParaElCentro(conGeneral).AsignarAContratoGeneralId.Should().BeNull();
        alta.ParaElCentro(asignado).AsignarAContratoGeneralId.Should().Be(general);
        alta.ParaElCentro(asignado).ComoContratoGeneral.Should().BeFalse();
    }

    private sealed class Mediador(RequisitoNoAplicaContratoDto[] filas) : ISender
    {
        public List<object> Enviadas { get; } = [];
        public Result<Guid> Ajuste { get; set; } = Result.Exito(Guid.NewGuid());

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            object respuesta = request switch
            {
                ObtenerRequisitosNoAplicaContratoQuery q => new RequisitosNoAplicaContratoDto(q.ContratoAccesoId, false, new DateOnly(2026, 12, 24), filas),
                CrearAjusteRequisitoContratoCommand => Ajuste,
                _ => throw new InvalidOperationException(request.GetType().Name),
            };
            return Task.FromResult((TResponse)respuesta);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
