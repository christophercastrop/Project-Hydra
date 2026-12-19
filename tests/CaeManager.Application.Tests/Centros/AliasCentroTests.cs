using System.Data.Common;
using CaeManager.Application.Centros.Commands.AnadirAliasCentro;
using CaeManager.Application.Centros.Commands.QuitarAliasCentro;
using CaeManager.Application.Centros.Queries.ObtenerAliasDeCentro;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

/// <summary>Los nombres alternativos de un Centro: quién los apunta, quién los ve y qué se rechaza.</summary>
public class AliasCentroTests
{
    private static readonly Guid Autor = Guid.NewGuid();

    private readonly Centro _centro = new(Guid.NewGuid(), Guid.NewGuid(), "Planta Norte");
    private readonly RepositorioFalso _alias = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly DescarteCambiosPendientesFalso _descarte = new();

    private Task<Domain.Common.Result> AnadirAsync(
        string texto, ClaseAliasCentro clase = ClaseAliasCentro.OtroNombre, AlcanceDatosServiceFalso? alcance = null, bool conAutor = true)
    {
        var centros = new CentroRepositorioFalso();
        centros.Centros.Add(_centro);
        return new AnadirAliasCentroCommandHandler(
                centros, _alias, alcance ?? new AlcanceDatosServiceFalso(), new CurrentUserServiceFalso(conAutor ? Autor : null), _unitOfWork, _descarte)
            .Handle(new AnadirAliasCentroCommand(_centro.Id, texto, clase, OrigenAliasCentro.Correo), CancellationToken.None);
    }

    private Task<Domain.Common.Result> QuitarAsync(Guid aliasId, AlcanceDatosServiceFalso? alcance = null)
    {
        var centros = new CentroRepositorioFalso();
        centros.Centros.Add(_centro);
        return new QuitarAliasCentroCommandHandler(centros, _alias, alcance ?? new AlcanceDatosServiceFalso(), _unitOfWork)
            .Handle(new QuitarAliasCentroCommand(_centro.Id, aliasId), CancellationToken.None);
    }

    private static AlcanceDatosServiceFalso SinGestion() => new(centroIdsParaGestion: [Guid.NewGuid()]);

    [Fact]
    public async Task Apunta_el_nombre_con_su_autor_y_procedencia()
    {
        (await AnadirAsync(" Río Claro ")).EsExitoso.Should().BeTrue();

        var alias = _alias.Lista.Should().ContainSingle().Subject;
        alias.Texto.Should().Be("Río Claro");
        alias.CentroId.Should().Be(_centro.Id);
        alias.ConfirmadoPorUsuarioId.Should().Be(Autor);
        alias.Origen.Should().Be(OrigenAliasCentro.Correo);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Repetirlo_no_duplica_aunque_cambien_acentos_o_mayusculas()
    {
        await AnadirAsync("Río Claro");

        (await AnadirAsync("RIO CLARO")).EsExitoso.Should().BeTrue();
        _alias.Lista.Should().ContainSingle();
    }

    [Fact]
    public async Task Si_otra_persona_lo_apunta_a_la_vez_se_dice_y_no_quedan_cambios_pendientes()
    {
        _unitOfWork.ExcepcionAlGuardar = new DbUpdateException("índice único", new ErrorDeBase("23505"));

        (await AnadirAsync("Río Claro")).Error.Codigo.Should().Be("CentroAlias.ApuntadoALaVez");
        _descarte.VecesDescartado.Should().Be(1);

        _unitOfWork.ExcepcionAlGuardar = new DbUpdateException("otro fallo", new ErrorDeBase("23503"));
        await FluentActions.Awaiting(() => AnadirAsync("Nave 3")).Should().ThrowAsync<DbUpdateException>();
    }

    private sealed class ErrorDeBase(string estado) : DbException("error de base")
    {
        public override string SqlState => estado;
    }

    [Fact]
    public async Task El_mismo_nombre_no_puede_ser_de_este_Centro_y_a_la_vez_no_serlo()
    {
        await AnadirAsync("Planta Norte II", ClaseAliasCentro.NoConfundir);

        (await AnadirAsync("planta norte ii")).Error.Codigo.Should().Be("CentroAlias.Contradictorio");
        _alias.Lista.Should().ContainSingle();
    }

    [Fact]
    public async Task Rechaza_el_nombre_oficial_la_falta_de_autor_y_pasar_del_maximo()
    {
        (await AnadirAsync("planta norte")).Error.Codigo.Should().Be("CentroAlias.EsElNombre");
        (await AnadirAsync("Otro", conAutor: false)).Error.Codigo.Should().Be("CentroAlias.SinAutor");

        for (var i = 0; i < CentroAlias.MaximoPorCentro; i++)
            (await AnadirAsync($"Nombre {i}")).EsExitoso.Should().BeTrue();

        (await AnadirAsync("Uno de más")).Error.Codigo.Should().Be("CentroAlias.Demasiados");
    }

    [Fact]
    public async Task Sin_gestion_sobre_el_Centro_no_se_apunta_ni_se_quita_y_responde_no_encontrado()
    {
        await AnadirAsync("Río Claro");

        (await AnadirAsync("Otro", alcance: SinGestion())).Error.Codigo.Should().Be("Centro.NoEncontrado");
        (await QuitarAsync(_alias.Lista[0].Id, SinGestion())).Error.Codigo.Should().Be("Centro.NoEncontrado");
        _alias.Lista.Should().ContainSingle();
    }

    [Fact]
    public async Task Quitar_solo_alcanza_a_los_nombres_de_ese_Centro()
    {
        await AnadirAsync("Río Claro");
        var deOtroCentro = new CentroAlias(Guid.NewGuid(), "Ajeno", default, default, Autor, DateTime.UtcNow);
        _alias.Lista.Add(deOtroCentro);

        (await QuitarAsync(deOtroCentro.Id)).EsExitoso.Should().BeTrue();
        _alias.Lista.Should().HaveCount(2);

        (await QuitarAsync(_alias.Lista[0].Id)).EsExitoso.Should().BeTrue();
        _alias.Lista.Should().Equal(deOtroCentro);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(" - ", false)]
    [InlineData("A", false)]
    [InlineData("L. A.", false)]
    [InlineData("P.T.R.", true)]
    [InlineData("Río Claro", true)]
    public void El_validador_exige_letras_o_numeros(string texto, bool valido) =>
        new AnadirAliasCentroCommandValidator()
            .Validate(new AnadirAliasCentroCommand(Guid.NewGuid(), texto, default, default)).IsValid.Should().Be(valido);

    [Fact]
    public async Task La_lista_avisa_del_nombre_compartido_solo_con_Centros_que_ve_quien_consulta()
    {
        var visible = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Planta Sur");
        var oculto = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Polígono Sur");
        var contexto = Contexto(visible, oculto);
        contexto.ListaCentrosAlias.Add(Alias(_centro.Id, "Polígono Sur"));
        contexto.ListaCentrosAlias.Add(Alias(visible.Id, "poligono sur"));

        var lista = await ConsultarAsync(contexto, new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, centroIdsVisibles: [_centro.Id, visible.Id], centroIdsParaGestion: [_centro.Id]));

        lista.Should().ContainSingle().Which.TambienEn.Should().Equal("Planta Sur");
    }

    [Fact]
    public async Task Sin_gestion_o_sin_poder_leer_la_nota_interna_la_lista_llega_vacia()
    {
        var contexto = Contexto();
        contexto.ListaCentrosAlias.Add(Alias(_centro.Id, "Río Claro"));

        (await ConsultarAsync(contexto, new AlcanceDatosServiceFalso())).Should().ContainSingle();
        (await ConsultarAsync(contexto, SinGestion())).Should().BeEmpty();
        (await ConsultarAsync(contexto, new AlcanceDatosServiceFalso(), puedeLeer: false)).Should().BeEmpty();
    }

    private CentrosQueryContextFalso Contexto(params Centro[] otros)
    {
        var contexto = new CentrosQueryContextFalso();
        contexto.ListaCentros.Add(_centro);
        contexto.ListaCentros.AddRange(otros);
        return contexto;
    }

    private static CentroAlias Alias(Guid centroId, string texto) =>
        new(centroId, texto, ClaseAliasCentro.OtroNombre, OrigenAliasCentro.Correo, Autor, DateTime.UtcNow);

    private Task<IReadOnlyList<AliasDeCentroDto>> ConsultarAsync(
        CentrosQueryContextFalso contexto, AlcanceDatosServiceFalso alcance, bool puedeLeer = true) =>
        new ObtenerAliasDeCentroQueryHandler(
                contexto, alcance, new Inbound.ContratosAcceso.PoliticaNotaInternaFalsa(puedeLeer), new DirectorioUsuariosServiceFalso())
            .Handle(new ObtenerAliasDeCentroQuery(_centro.Id), CancellationToken.None);

    private sealed class RepositorioFalso : ICentroAliasRepository
    {
        public List<CentroAlias> Lista { get; } = [];

        public Task<IReadOnlyList<CentroAlias>> ListarPorCentroAsync(Guid centroId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CentroAlias>>(Lista.Where(a => a.CentroId == centroId).ToList());

        public void Agregar(CentroAlias alias) => Lista.Add(alias);

        public void Quitar(CentroAlias alias) => Lista.Remove(alias);
    }
}
