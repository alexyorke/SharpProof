public class Node<TKey>
{
    private Node<TKey> _parent;
    public virtual Node<TKey> Parent { get { return this._parent; } }
}
public class RedNode<TKey> : Node<TKey>
{
    public new RedNode<TKey> Parent { get { return (RedNode<TKey>)base.Parent; } }
}
public class Map<TKey>
{
    public RedNode<TKey> Target(RedNode<TKey> node)
    {
        return node == null ? null : node.Parent;
    }
}
