using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Zero-boxing generic particle pool trimmer for List&lt;T&gt; (handles both class and struct particles
    /// with zero heap allocation) plus a safe IList fallback.
    /// Evicts oldest particles first so fresh attack telegraphs and impacts remain visible.
    /// </summary>
    internal interface IParticlePoolTrimmer
    {
        string PoolName { get; }
        bool HasPositionCulling { get; }
        int Trim(int maxCount, bool cullOffscreen, float minX, float maxX, float minY, float maxY);
    }

    internal static class ParticlePoolFactory
    {
        public static IParticlePoolTrimmer TryCreateFromStaticMember(Type ownerType, MemberInfo member, string label)
        {
            Type memberType = GetMemberType(member);
            if (memberType == null)
                return null;

            Func<object> getter = CompileStaticGetter(member);
            if (getter == null)
                return null;

            return CreateForCollectionType(getter, memberType, label);
        }

        public static IParticlePoolTrimmer TryCreateFromInstanceMember(
            Func<object> ownerGetter,
            Type ownerType,
            MemberInfo member,
            string label)
        {
            Type memberType = GetMemberType(member);
            if (memberType == null)
                return null;

            Func<object> getter = CompileChainedGetter(ownerGetter, ownerType, member);
            if (getter == null)
                return null;

            return CreateForCollectionType(getter, memberType, label);
        }

        private static IParticlePoolTrimmer CreateForCollectionType(Func<object> listGetter, Type collectionType, string label)
        {
            if (collectionType.IsGenericType && collectionType.GetGenericTypeDefinition() == typeof(List<>))
            {
                try
                {
                    Type elemType = collectionType.GetGenericArguments()[0];
                    Type trimmerType = typeof(GenericListTrimmer<>).MakeGenericType(elemType);
                    return (IParticlePoolTrimmer)Activator.CreateInstance(trimmerType, listGetter, label);
                }
                catch
                {
                    // iOS Full-AOT fallback for modded struct List<T> pools
                    return new NonGenericIListTrimmer(listGetter, label);
                }
            }

            if (!collectionType.IsArray && typeof(IList).IsAssignableFrom(collectionType))
            {
                return new NonGenericIListTrimmer(listGetter, label);
            }

            return null;
        }

        public static Type GetMemberType(MemberInfo m)
        {
            return m switch
            {
                FieldInfo f => f.FieldType,
                PropertyInfo p => p.PropertyType,
                _ => null
            };
        }

        public static Func<object> CompileStaticGetter(MemberInfo m)
        {
            try
            {
                Expression expr;
                if (m is FieldInfo f)
                    expr = Expression.Field(null, f);
                else if (m is PropertyInfo p && p.CanRead && p.GetIndexParameters().Length == 0)
                    expr = Expression.Property(null, p);
                else
                    return null;

                return Expression.Lambda<Func<object>>(Expression.Convert(expr, typeof(object))).Compile(OptimizerCache.PreferInterpretedExpressions);
            }
            catch
            {
                return null;
            }
        }

        private static Func<object> CompileChainedGetter(Func<object> ownerGetter, Type ownerType, MemberInfo m)
        {
            try
            {
                ParameterExpression objParam = Expression.Parameter(typeof(object), "o");
                UnaryExpression cast = Expression.Convert(objParam, ownerType);
                Expression access;
                if (m is FieldInfo f)
                    access = Expression.Field(cast, f);
                else if (m is PropertyInfo p && p.CanRead && p.GetIndexParameters().Length == 0)
                    access = Expression.Property(cast, p);
                else
                    return null;

                Func<object, object> memberGetter = Expression.Lambda<Func<object, object>>(
                    Expression.Convert(access, typeof(object)), objParam).Compile(OptimizerCache.PreferInterpretedExpressions);

                return () =>
                {
                    object owner = ownerGetter();
                    return owner != null ? memberGetter(owner) : null;
                };
            }
            catch
            {
                return null;
            }
        }

        public static Func<T, Vector2> CompileTypedPositionGetter<T>()
        {
            try
            {
                Type t = typeof(T);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                MemberInfo posMember = FindPositionMember(t, flags);
                if (posMember == null)
                    return null;

                ParameterExpression p = Expression.Parameter(t, "p");
                Expression access = posMember is FieldInfo f
                    ? Expression.Field(p, f)
                    : Expression.Property(p, (PropertyInfo)posMember);

                return Expression.Lambda<Func<T, Vector2>>(access, p).Compile(OptimizerCache.PreferInterpretedExpressions);
            }
            catch
            {
                return null;
            }
        }

        private static MemberInfo FindPositionMember(Type t, BindingFlags flags)
        {
            string[] names = { "Position", "position", "Pos", "pos", "Center", "center" };
            for (int i = 0; i < names.Length; i++)
            {
                FieldInfo f = t.GetField(names[i], flags);
                if (f != null && f.FieldType == typeof(Vector2))
                    return f;

                PropertyInfo p = t.GetProperty(names[i], flags);
                if (p != null && p.CanRead && p.GetIndexParameters().Length == 0 && p.PropertyType == typeof(Vector2))
                    return p;
            }

            return null;
        }
    }

    internal sealed class GenericListTrimmer<T> : IParticlePoolTrimmer
    {
        private readonly Func<object> _listGetter;
        private readonly Func<T, Vector2> _posGetter;
        private bool _faulted;

        public string PoolName { get; }
        public bool HasPositionCulling => _posGetter != null;

        public GenericListTrimmer(Func<object> listGetter, string poolName)
        {
            _listGetter = listGetter;
            PoolName = poolName;
            _posGetter = ParticlePoolFactory.CompileTypedPositionGetter<T>();
        }

        public int Trim(int maxCount, bool cullOffscreen, float minX, float maxX, float minY, float maxY)
        {
            if (_faulted)
                return 0;

            try
            {
                if (_listGetter() is not List<T> list)
                    return 0;

                int count = list.Count;
                if (count == 0)
                    return 0;

                if (maxCount < 0)
                    maxCount = 0;

                int removed = 0;
                int surviving = count;
                Span<T> span = CollectionsMarshal.AsSpan(list);

                if (cullOffscreen && _posGetter != null)
                {
                    // Order-preserving forward compaction via bounds-check-free Span<T>
                    int writeIdx = 0;
                    for (int i = 0; i < count; i++)
                    {
                        T item = span[i];
                        if (item != null)
                        {
                            Vector2 pos = _posGetter(item);
                            if ((pos.X != 0f || pos.Y != 0f) &&
                                (pos.X < minX || pos.X > maxX || pos.Y < minY || pos.Y > maxY))
                            {
                                removed++;
                                continue;
                            }
                        }

                        if (writeIdx != i)
                            span[writeIdx] = item;
                        writeIdx++;
                    }
                    surviving = writeIdx;
                }

                if (surviving > maxCount)
                {
                    int excess = surviving - maxCount;
                    if (maxCount > 0)
                        span.Slice(excess, maxCount).CopyTo(span);
                    list.RemoveRange(maxCount, count - maxCount);
                    removed += excess;
                }
                else if (surviving < count)
                {
                    list.RemoveRange(surviving, count - surviving);
                }

                return removed;
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip($"ParticlePool.{PoolName}", "UltraOptimizer", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                return 0;
            }
        }
    }

    internal sealed class NonGenericIListTrimmer : IParticlePoolTrimmer
    {
        private readonly Func<object> _listGetter;
        private bool _faulted;

        public string PoolName { get; }
        public bool HasPositionCulling => false;

        public NonGenericIListTrimmer(Func<object> listGetter, string poolName)
        {
            _listGetter = listGetter;
            PoolName = poolName;
        }

        public int Trim(int maxCount, bool cullOffscreen, float minX, float maxX, float minY, float maxY)
        {
            if (_faulted)
                return 0;

            try
            {
                if (_listGetter() is not IList list || list.IsFixedSize || list.IsReadOnly)
                    return 0;

                if (maxCount < 0)
                    maxCount = 0;

                int count = list.Count;
                if (count <= maxCount)
                    return 0;

                // O(N) compaction: shift surviving tail down and pop from end (avoids O(N^2) RemoveAt(0) shifts)
                int excess = count - maxCount;
                for (int i = 0; i < maxCount; i++)
                    list[i] = list[i + excess];
                for (int i = count - 1; i >= maxCount; i--)
                    list.RemoveAt(i);

                return excess;
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip($"ParticlePool.{PoolName}", "UltraOptimizer", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                return 0;
            }
        }
    }
}
