using FluentResults;
using MediatR;

namespace CRA.Shared.Kernel.Cqrs;

/// <summary>
/// Marker interface for commands that do not return a value.
/// </summary>
public interface ICommand : IRequest<Result>;

/// <summary>
/// Marker interface for commands that return a result.
/// </summary>
/// <typeparam name="TResult">The type of the result.</typeparam>
public interface ICommand<TResult> : IRequest<Result<TResult>>;

/// <summary>
/// Marker interface for queries.
/// </summary>
/// <typeparam name="TResult">The type of the result.</typeparam>
public interface IQuery<TResult> : IRequest<Result<TResult>>;
