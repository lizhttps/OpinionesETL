namespace OpinionesETL.Data.Models.DW;

public class FactOpinion
{
    public int IdOpinion { get; set; }
    public int? IdCliente { get; set; }
    public int IdProducto { get; set; }
    public int IdFecha { get; set; }
    public int IdFuente { get; set; }
    public int? IdClasificacion { get; set; }
    public string Comentario { get; set; } = string.Empty;
    public int? PuntajeSatisfaccion { get; set; }
}