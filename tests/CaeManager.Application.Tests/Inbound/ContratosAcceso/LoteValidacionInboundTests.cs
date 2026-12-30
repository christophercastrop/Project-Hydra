using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public partial class EvidenciasInboundTests
{
    private readonly Guid _tce = Guid.NewGuid();
    private readonly ComprobantesFalsos _comprobantes = new();
    private readonly AcreditacionFalsa _lectura = new();

    private sealed class AcreditacionFalsa : IAcreditacionLoteInbound
    {
        public AcreditacionLoteInbound Datos { get; } = new(Guid.NewGuid(), Guid.NewGuid(), HuellaDelContenido,
            Renovacion: true, TodoCorrecto: true, AptitudMedica: false, RiesgoEspecial: false, Maquinaria: false, SubidoPorQuienValida: false);
        public Dictionary<Guid, AcreditacionLoteInbound?> PorContrato { get; } = [];

        public Task<AcreditacionLoteInbound?> ObtenerAsync(ElementoLoteValidacionInbound elemento, CancellationToken ct) =>
            Task.FromResult(PorContrato.GetValueOrDefault(elemento.ContratoAccesoId, Datos));
    }

    private sealed class ComprobantesFalsos : IProteccionLoteInbound
    {
        private readonly Dictionary<string, object> _emitidos = [];
        private string Emitir(object dato)
        {
            var clave = Guid.NewGuid().ToString();
            _emitidos.Add(clave, dato);
            return clave;
        }
        public string Proteger(AperturaLoteInbound apertura) => Emitir(apertura);
        public string Proteger(ConjuntoVeredictosInbound conjunto) => Emitir(conjunto);
        public AperturaLoteInbound? LeerApertura(string comprobante) => _emitidos.GetValueOrDefault(comprobante) as AperturaLoteInbound;
        public ConjuntoVeredictosInbound? LeerConjunto(string comprobante) => _emitidos.GetValueOrDefault(comprobante) as ConjuntoVeredictosInbound;
    }

    private ContratoAcceso OtroCentro(Guid? tenant = null, Guid? centroId = null)
    {
        TenantDeEntidad.Fijar(_contrato, _tce);
        _lector.Documentos[0] = _lector.Documentos[0] with { TipoDocumentoNombre = _tipoFormacion.Nombre };
        var centro = new Centro(_cliente, _cliente, "Otro Centro");
        _centros.ListaCentros.Add(centro);
        var contrato = ContratoAcceso.Crear(_cliente, centroId ?? centro.Id, _empresas.ListaEmpresas[0].Id,
            FechasDelOriginal.Emision, null, null);
        contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(TenantDeEntidad.Fijar(contrato, tenant ?? _tce));
        return contrato;
    }

    private RegistrarVeredictoInboundCommandHandler RegistroLote(bool conLectura = true, ActorAuditoria? actor = null) =>
        new(new AutorizacionInboundQuePermite(), _contratos, new Requisitos.PlantillasRequisitosQueryContextFalso(_plantillas), _tipos, Alcance(_cliente), Gestor(), new ActorFijo(actor ?? SinImpersonacion),
            _lector, _originales, new EvidenciasQueryContextFalso(_repositorio.Agregadas), new VeredictosQueryContextFalso(_veredictos.Lista),
            _veredictos, _unidad, new RelojFijo(Ahora), _serializacionFechas, conLectura ? _lectura : null, _comprobantes);

    private async Task<RegistrarVeredictoInboundCommand> ProponerAsync(Guid otro)
    {
        var archivo = await new ObtenerArchivoParaValidarInboundQueryHandler(_contratos, Alcance(_cliente), Gestor(), _lector,
            _originales, new AutorizacionInboundQuePermite(), new EvidenciasQueryContextFalso(_repositorio.Agregadas),
            new VeredictosQueryContextFalso(_veredictos.Lista), _comprobantes)
            .Handle(new(_contrato.Id, _documento) { ParaLote = true }, CancellationToken.None);
        var grupo = new GrupoValidacionInboundDto(_lector.Documentos[0].TrabajadorId!.Value,
            _lectura.Datos.PlantillaId, _lectura.Datos.RequisitoId, [_contrato.Id, otro]);
        return ComandoVeredicto() with { Lote = new(grupo, archivo!.AperturaLote!, true) };
    }

    private Task<IReadOnlyList<DocumentoPendienteInboundDto>> ColaLoteAsync() =>
        new ObtenerColaValidacionInboundQueryHandler(_contratos, Alcance(_cliente), Gestor(), _lector,
            new EvidenciasQueryContextFalso(_repositorio.Agregadas), new Requisitos.PlantillasRequisitosQueryContextFalso(_plantillas), _tipos, _empresas, _centros, new AutorizacionInboundQuePermite(),
            new VeredictosQueryContextFalso(_veredictos.Lista), _lectura, new ActorFijo(SinImpersonacion)).Handle(new(), CancellationToken.None);

    [Fact]
    public async Task Sin_B26_ni_la_cola_ofrece_lote_ni_el_comando_acepta_un_grupo_fabricado()
    {
        var comando = await ProponerAsync(OtroCentro().Id);
        var cola = await Cola().Handle(new(), CancellationToken.None);
        cola.Should().HaveCount(2).And.OnlyContain(f => f.GrupoElegible == null);
        (await RegistroLote(conLectura: false).Handle(comando, CancellationToken.None)).Error.Should().Be(VeredictoInboundErrores.LoteNoAdmitido);
        _veredictos.Lista.Should().BeEmpty();
    }

    [Theory]
    [InlineData("sin lectura")]
    [InlineData("renovación desconocida")]
    [InlineData("primera entrega")]
    [InlineData("plantilla desconocida")]
    [InlineData("requisito desconocido")]
    [InlineData("lectura dudosa")]
    [InlineData("aptitud")]
    [InlineData("riesgo")]
    [InlineData("maquinaria")]
    [InlineData("exclusión desconocida")]
    [InlineData("autor desconocido")]
    public async Task La_falta_de_acreditacion_en_el_segundo_contrato_lo_excluye_y_anula_el_lote(string caso)
    {
        var otro = OtroCentro().Id;
        var comando = await ProponerAsync(otro);
        var datos = _lectura.Datos;
        _lectura.PorContrato[otro] = caso switch
        {
            "sin lectura" => null,
            "renovación desconocida" => datos with { Renovacion = null },
            "primera entrega" => datos with { Renovacion = false },
            "plantilla desconocida" => datos with { PlantillaId = Guid.Empty },
            "requisito desconocido" => datos with { RequisitoId = Guid.Empty },
            "lectura dudosa" => datos with { TodoCorrecto = false },
            "aptitud" => datos with { AptitudMedica = true },
            "riesgo" => datos with { RiesgoEspecial = true },
            "maquinaria" => datos with { Maquinaria = true },
            "exclusión desconocida" => datos with { RiesgoEspecial = null },
            "autor desconocido" => datos with { SubidoPorQuienValida = null },
            _ => throw new ArgumentOutOfRangeException(nameof(caso))
        };
        (await ColaLoteAsync()).Single(f => f.ContratoAccesoId == otro).GrupoElegible.Should().BeNull();
        (await RegistroLote().Handle(comando, CancellationToken.None)).Error.Should().Be(VeredictoInboundErrores.LoteNoAdmitido);
        _veredictos.Lista.Should().BeEmpty();
        _orden.Should().NotContain("SaveChanges");
    }

    [Fact]
    public async Task La_cola_agrupa_por_plantilla_y_requisito_y_el_comando_los_relee()
    {
        var otro = OtroCentro().Id;
        var comando = await ProponerAsync(otro);
        var cola = await ColaLoteAsync();
        cola.Should().HaveCount(2);
        foreach (var fila in cola)
            fila.GrupoElegible!.Contratos.Should().BeEquivalentTo([_contrato.Id, otro]);
        foreach (var cambio in new[] { _lectura.Datos with { PlantillaId = Guid.NewGuid() }, _lectura.Datos with { RequisitoId = Guid.NewGuid() } })
        {
            _lectura.PorContrato[otro] = cambio;
            (await ColaLoteAsync()).Should().OnlyContain(f => f.GrupoElegible!.Contratos.Count == 1);
            (await RegistroLote().Handle(comando, CancellationToken.None)).EsFallido.Should().BeTrue();
        }
        _veredictos.Lista.Should().BeEmpty();
    }

    [Fact]
    public async Task Dos_contratos_del_mismo_Centro_van_en_tandas_distintas_sin_excluir_a_los_demas_Centros()
    {
        var otroA = OtroCentro(centroId: _centro.Id);
        var contratosA = new[] { _contrato.Id, otroA.Id }.Order().ToArray();
        var b = OtroCentro().Id;
        var c = OtroCentro().Id;
        _contratos.ListaContratos.Sort((x, y) => y.Id.CompareTo(x.Id));

        var cola = await ColaLoteAsync();

        cola.Should().HaveCount(4);
        var primeraTanda = new[] { contratosA[0], b, c }.Order().ToArray();
        foreach (var id in primeraTanda)
            cola.Single(f => f.ContratoAccesoId == id).GrupoElegible!.Contratos.Should().Equal(primeraTanda);
        cola.Single(f => f.ContratoAccesoId == contratosA[1]).GrupoElegible!.Contratos.Should().Equal(contratosA[1]);
    }

    [Fact]
    public async Task La_cola_reparte_por_Centro_antes_de_dividir_la_primera_tanda_en_lotes_de_25_y_1()
    {
        for (var i = 0; i < 25; i++)
            OtroCentro();
        // El Centro repetido siempre abre la primera tanda, sea cual sea el orden de los identificadores.
        var primero = _contratos.ListaContratos.MinBy(c => c.Id)!;
        var otro = OtroCentro(centroId: primero.CentroId);
        var segundaTanda = new[] { primero.Id, otro.Id }.Max();
        _contratos.ListaContratos.Sort((x, y) => x.Id.CompareTo(y.Id));
        var contratos = _contratos.ListaContratos.Select(c => c.Id).ToArray();
        var primeraTanda = contratos.Where(id => id != segundaTanda).ToArray();

        var cola = await ColaLoteAsync();

        cola.Select(f => f.ContratoAccesoId).Order().Should().Equal(contratos);
        var primerLote = primeraTanda.Take(25).ToArray();
        foreach (var id in primerLote)
            cola.Single(f => f.ContratoAccesoId == id).GrupoElegible!.Contratos.Should().Equal(primerLote);
        cola.Single(f => f.ContratoAccesoId == primeraTanda[25]).GrupoElegible!.Contratos.Should().Equal(primeraTanda[25]);
        cola.Single(f => f.ContratoAccesoId == segundaTanda).GrupoElegible!.Contratos.Should().Equal(segundaTanda);
    }

    [Fact]
    public async Task Exige_revision_del_original_abierto_aceptacion_y_D12()
    {
        var comando = await ProponerAsync(OtroCentro().Id);
        var lote = comando.Lote!;
        foreach (var intento in new[]
        {
            comando with { Lote = lote with { OriginalRevisado = false } },
            comando with { Lote = lote with { Apertura = "inventada" } },
            comando with { Rechazo = ComandoRechazo().Rechazo },
            comando with { Lote = lote with { Grupo = lote.Grupo with { TrabajadorId = Guid.NewGuid() } } }
        })
            (await RegistroLote().Handle(intento, CancellationToken.None)).Error.Should().Be(VeredictoInboundErrores.LoteNoAdmitido);
        (await RegistroLote(actor: ConImpersonacion).Handle(comando, CancellationToken.None)).Error
            .Should().Be(EvidenciaInboundErrores.ValidarBajoImpersonacionNoDisponible);
        MarcarSubidoPorQuienLee();
        (await RegistroLote().Handle(comando, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.ValidaLoQueSubio);
        _veredictos.Lista.Should().BeEmpty();
    }

    [Theory]
    [InlineData("otro Tenant propietario")]
    [InlineData("Centro repetido")]
    [InlineData("contrato ajeno")]
    public async Task Un_contrato_incompatible_impide_el_alta_de_todos(string caso)
    {
        var otro = caso switch
        {
            "otro Tenant propietario" => OtroCentro(Guid.NewGuid()),
            "Centro repetido" => OtroCentro(centroId: _centro.Id),
            _ => ContratoDeOtroClienteEmpresarial()
        };
        var comando = await ProponerAsync(otro.Id);
        var resultado = await RegistroLote().Handle(comando, CancellationToken.None);
        if (caso == "contrato ajeno")
        {
            resultado.Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
            _lector.ContratosLeidos.Should().NotContain(otro.Id);
        }
        else
            resultado.Error.Should().Be(VeredictoInboundErrores.LoteNoAdmitido);
        _veredictos.Lista.Should().BeEmpty();
    }

    [Fact]
    public async Task Relee_la_autorizacion_del_segundo_contrato_tras_el_primer_bloqueo()
    {
        var segundo = OtroCentro().Id;
        var comando = await ProponerAsync(segundo);
        _serializacionFechas.AntesDeBloquear = () => _lector.ContratosSinAutorizacion.Add(segundo);

        (await RegistroLote().Handle(comando, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        _veredictos.Lista.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retirar_la_asignacion_durante_la_espera_devuelve_NoEncontrada_en_ambos_contratos(bool enApertura)
    {
        var segundo = OtroCentro().Id;
        var comando = await ProponerAsync(segundo);
        _serializacionFechas.AntesDeBloquear = () => _serializacionFechas.ContratosSinAsignacion.Add(enApertura ? _contrato.Id : segundo);

        (await RegistroLote().Handle(comando, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        _veredictos.Lista.Should().BeEmpty();
    }

    [Fact]
    public async Task El_lote_admite_el_mismo_numero_con_otro_formato_entre_listados()
    {
        var comando = await ProponerAsync(OtroCentro().Id);
        _serializacionFechas.AntesDeListar = () =>
            _lector.Documentos[0] = _lector.Documentos[0] with { TrabajadorDni = "12.345.678-z" };

        (await RegistroLote().Handle(comando, default)).EsExitoso.Should().BeTrue();
        _veredictos.Lista.Should().HaveCount(2);
    }

    [Fact]
    public async Task Rechaza_el_lote_si_solo_cambia_SubidoPorQuienLee_entre_la_preparacion_y_el_segundo_listado()
    {
        var comando = await ProponerAsync(OtroCentro().Id);
        _serializacionFechas.AntesDeListar = MarcarSubidoPorQuienLee;

        (await RegistroLote().Handle(comando, CancellationToken.None)).Error.Should().Be(VeredictoInboundErrores.LoteNoAdmitido);
        _veredictos.Lista.Should().BeEmpty();
    }

    [Fact]
    public async Task Repite_D12_para_el_segundo_contrato_con_el_original_bloqueado()
    {
        var otro = OtroCentro().Id;
        var comando = await ProponerAsync(otro);
        _serializacionFechas.AntesDeBloquear = () => _lectura.PorContrato[otro] = _lectura.Datos with { SubidoPorQuienValida = true };
        (await RegistroLote().Handle(comando, CancellationToken.None)).Error.Should().Be(VeredictoInboundErrores.LoteNoAdmitido);
        _veredictos.Lista.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task El_lote_no_vuelve_a_decidir_un_contrato_que_otra_peticion_decidio_y_deshizo_mientras_tanto(bool enApertura, bool enElBloqueo)
    {
        var segundo = OtroCentro().Id;
        var comando = await ProponerAsync(segundo);
        // En el bloqueo, o mientras se prepara el primer contrato y todavía no se ha llegado al segundo.
        if (enElBloqueo)
            _serializacionFechas.AntesDeBloquear = OtraDecideYDeshace;
        else
            _lector.DespuesDeListar = () =>
            {
                _lector.DespuesDeListar = null;
                OtraDecideYDeshace();
            };

        (await RegistroLote().Handle(comando, CancellationToken.None)).Error.Should().Be(VeredictoInboundErrores.OtraDecisionMientras);
        _veredictos.Lista.Should().ContainSingle().Which.Estado.Should().Be(EstadoVeredictoInbound.Deshecho);

        void OtraDecideYDeshace()
        {
            var objeto = new VeredictoInbound.Objeto(enApertura ? _contrato.Id : segundo, _tenantContratista, _documento,
                HuellaDelContenido, _tipoFormacion.Id, FechasDelOriginal.Emision, FechasDelOriginal.Vencimiento);
            var otra = VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, _gestor, Ahora.AddSeconds(-2).UtcDateTime);
            otra.Deshacer(_gestor, Ahora.AddSeconds(-1).UtcDateTime);
            _veredictos.Lista.Add(otra);
        }
    }

    [Fact]
    public async Task La_huella_se_repite_bajo_bloqueo_aunque_la_referencia_y_las_fechas_no_cambien()
    {
        var comando = await ProponerAsync(OtroCentro().Id);
        _serializacionFechas.AntesDeBloquear = () => _originales.Archivos[(_tenantContratista, _referenciaOriginal)] = [1, 2, 3];
        (await RegistroLote().Handle(comando, CancellationToken.None)).Error.Should().Be(VeredictoInboundErrores.OriginalCambiado);
        _veredictos.Lista.Should().BeEmpty();
    }

    [Fact]
    public async Task Veinticinco_Centros_entran_en_un_guardado_y_veintiseis_no_entran()
    {
        var ids = Enumerable.Range(0, 25).Select(_ => OtroCentro().Id).Prepend(_contrato.Id).ToArray();
        var comando = await ProponerAsync(ids[1]);
        RegistrarVeredictoInboundCommand Tomar(int n) =>
            comando with { Lote = comando.Lote! with { Grupo = comando.Lote!.Grupo with { Contratos = ids[..n] } } };
        (await RegistroLote().Handle(Tomar(26), CancellationToken.None)).EsFallido.Should().BeTrue();
        _veredictos.Lista.Should().BeEmpty();
        (await RegistroLote().Handle(Tomar(25), CancellationToken.None)).EsExitoso.Should().BeTrue();
        _veredictos.Lista.Should().HaveCount(25).And.OnlyContain(v => v.Via == ViaVeredictoInbound.Lote
            && v.Tipo == TipoVeredictoInbound.Validado && v.HuellaOriginalSha256 == HuellaDelContenido);
        _orden.Should().ContainSingle(x => x == "SaveChanges");
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public async Task Solo_el_autor_con_el_comprobante_completo_puede_deshacer_hasta_el_segundo_diez(int segundos, bool admite)
    {
        var comando = await ProponerAsync(OtroCentro().Id);
        var resultado = (await RegistroLote().Handle(comando, CancellationToken.None)).Should().BeOfType<ResultadoLoteInbound>().Subject;
        foreach (var fila in _veredictos.Lista)
            TenantDeEntidad.Fijar(fila, _tce);
        var deshacer = new DeshacerVeredictoInboundCommand(resultado.Valor) { ComprobanteLote = resultado.ComprobanteDeshacer };
        DeshacerVeredictoInboundCommandHandler Handler(Guid usuario, ActorAuditoria? actor = null) =>
            new(new AutorizacionInboundQuePermite(), _contratos, Alcance(_cliente), Gestor(usuario), _veredictos, _unidad,
                new RelojFijo(Ahora.AddSeconds(segundos)), _descarte, _comprobantes, new TransaccionDeComandoFalsa(),
                new ActorFijo(actor ?? ActorAuditoria.Normal(usuario)));
        (await Handler(_gestor, ConImpersonacion).Handle(deshacer, CancellationToken.None)).EsFallido.Should().BeTrue();
        (await Handler(Guid.NewGuid()).Handle(deshacer, CancellationToken.None)).EsFallido.Should().BeTrue();
        (await Handler(_gestor).Handle(new(resultado.Valor), CancellationToken.None)).EsFallido.Should().BeTrue();
        (await Handler(_gestor).Handle(deshacer with { ComprobanteLote = "parcial" }, CancellationToken.None)).EsFallido.Should().BeTrue();
        _veredictos.Lista.Should().HaveCount(2).And.OnlyContain(v => v.Estado == EstadoVeredictoInbound.EnVentana);
        (await Handler(_gestor).Handle(deshacer, CancellationToken.None)).EsExitoso.Should().Be(admite);
        _veredictos.Lista.Should().OnlyContain(v => v.Estado == (admite ? EstadoVeredictoInbound.Deshecho : EstadoVeredictoInbound.EnVentana));
    }
}
