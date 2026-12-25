namespace Void.EXStremio.Web.Models {
    public class GraphqlQuery<T> {
        public required string OperationName { get; set; }
        public required T Variables { get; set; }
        public required string Query { get; set; }
    }
}
