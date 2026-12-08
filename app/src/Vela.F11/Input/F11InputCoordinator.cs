using Vela.Contracts;
using System.Text;
using System.Text.Json;
namespace Vela.F11.Input;
public sealed class F11InputCoordinator(IF11InputWorkerPort worker,TimeProvider? clock=null)
{
    private readonly TimeProvider time=clock??TimeProvider.System;
    private readonly SemaphoreSlim admission=new(1,1);
    private int poisoned;
    private string? poisonReason;
    private sealed class OperationState
    {
        public IF11StagedInputTransaction? Transaction;
        public Task<KernelResult<F11StagedInput>>? NativeTerminal;
        public bool Committed;
    }
    public Task<F11InputOutcome> ConfigureAsync(string json,CancellationToken cancellationToken=default)
        => RunAsync(json,null,cancellationToken);
    public Task<F11InputOutcome> ImportAsync(F11HistoricalInput input,CancellationToken cancellationToken=default)
        => RunAsync(null,input,cancellationToken);

    private async Task<F11InputOutcome> RunAsync(string? json,F11HistoricalInput? input,CancellationToken caller)
    {
        if(caller.IsCancellationRequested)return new(ErrorCode.Cancelled);
        if(!admission.Wait(0))return new(ErrorCode.Busy,"An input transaction is already active.");
        try
        {
            if(Volatile.Read(ref poisoned)!=0)
                return new(ErrorCode.InternalError,"Input owner is quarantined; recover or replace this coordinator. "+poisonReason);
            var duration=input is null?F11InputPolicy.ConfigurationDuration:F11InputPolicy.ImportDuration;
            var deadline=new F11InputDeadline(time,time.GetTimestamp(),duration);
            using var timeout=new CancellationTokenSource(duration,time);
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(caller,timeout.Token);
            var operation=new OperationState();
            F11InputOutcome outcome;
            try{outcome=await RunCoreAsync(json,input,caller,deadline,timeout,linked,operation);}
            catch(Exception exception)
            {
                Poison("Input transaction failed without an authoritative result: "+exception.Message);
                outcome=new(ErrorCode.InternalError,exception.Message,Committed:operation.Committed);
            }
            var cleanupError=await CleanupAsync(operation);
            if(cleanupError is not null)
            {
                var original=outcome.Message is null?outcome.ErrorCode.ToString():outcome.ErrorCode+": "+outcome.Message;
                return outcome with{ErrorCode=ErrorCode.InternalError,Message="Input cleanup failed: "+cleanupError+"\nOriginal input result: "+original};
            }
            return outcome;
        }
        finally
        {
            // Releases only the physical semaphore. Poison still blocks every later Begin.
            admission.Release();
        }
    }

    private void Poison(string reason)
    {
        poisonReason=reason;
        Volatile.Write(ref poisoned,1);
    }

    private async Task<string?> CleanupAsync(OperationState operation)
    {
        if(operation.Transaction is not{} transaction)return null;
        var errors=new List<string>();
        void Uncertain(string phase,Exception exception)
        {
            errors.Add(phase+": "+exception.Message);
            Poison(string.Join("; ",errors));
        }
        if(!operation.Committed)
        {
            try{await transaction.AbortAndDrainAsync();}
            catch(Exception exception){Uncertain("abort/drain",exception);}
            if(operation.NativeTerminal is not null)
            {
                try{await operation.NativeTerminal;}
                catch(OperationCanceledException){}
                catch(Exception exception){Uncertain("native terminal",exception);}
            }
        }
        // Attempt this even when abort/drain or the terminal failed; it runs after the known terminal settled.
        try{await transaction.DisposeAsync();}
        catch(Exception exception){Uncertain("dispose",exception);}
        return errors.Count==0?null:string.Join("; ",errors);
    }

    private async Task<F11InputOutcome> RunCoreAsync(string? json,F11HistoricalInput? input,CancellationToken caller,
        F11InputDeadline deadline,CancellationTokenSource timeout,CancellationTokenSource linked,OperationState operation)
    {
        IF11StagedInputTransaction? transaction=null;
        Task<KernelResult<F11StagedInput>>? nativeTerminal=null;
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            if(input is not null&&(input.DeclaredBytes<0||input.DeclaredBytes>F11InputPolicy.ImportBytes))
                return new(ErrorCode.ImportFailed,"文件字节数超过 500,000,000 bytes，已拒绝导入。");
            if(input is null)
            {
                if(json is null)return new(ErrorCode.InvalidArgument,"Configuration JSON is required.");
                if(new UTF8Encoding(false,true).GetByteCount(json)>F11InputPolicy.ConfigurationUtf8Bytes)
                    return new(ErrorCode.ConfigurationInvalid,"配置 JSON 超过 1,000,000 UTF-8 bytes，整次拒绝。");
            }
            var current=await worker.GetCurrentCatalogAsync(linked.Token);
            if(!current.IsSuccess)return new(current.ErrorCode,current.Message);
            var catalog=current.Value;
            if(catalog is null||catalog.WorkerGeneration==Guid.Empty||catalog.InputGeneration is <0 or long.MaxValue)
                return new(ErrorCode.ProtocolMismatch,"Current Worker/input generation is invalid.");
            if(input is null)
            {
                var guard=GuardKeys(json!,catalog);
                if(guard is not null)return guard;
            }
            linked.Token.ThrowIfCancellationRequested();
            if(deadline.Expired)return TimeoutOutcome(input is not null);
            // Begin must return or settle its candidate acquisition; no unowned late acquisition is abandoned.
            var opened=await worker.BeginIsolatedAsync(catalog,deadline,linked.Token);
            if(!opened.IsSuccess)return new(opened.ErrorCode,opened.Message);
            transaction=opened.Value;
            operation.Transaction=transaction;
            if(transaction is null)return new(ErrorCode.ProtocolMismatch,"Worker did not return an isolated transaction.");
            linked.Token.ThrowIfCancellationRequested();
            nativeTerminal=input is null?transaction.ConfigureAsync(json!,linked.Token):transaction.ImportAsync(input,linked.Token);
            operation.NativeTerminal=nativeTerminal;
            var staged=await nativeTerminal.WaitAsync(linked.Token);
            if(!staged.IsSuccess)
                return new(staged.ErrorCode,input is not null&&staged.ErrorCode==ErrorCode.ImportFailed
                    ?"文件损坏或格式不支持"+(string.IsNullOrEmpty(staged.Message)?"":"\n"+staged.Message):staged.Message);
            if(staged.Value is not{} value||!value.NativeSwitchTypesChecked)
                return new(ErrorCode.ProtocolMismatch,"Worker native switch-type validation was not completed.");
            if(input is not null)
            {
                if(!value.HistoricalTcoFilteringApplied||value.CompatibilityChanges is null||value.SceneValidation is null)
                    return new(ErrorCode.ProtocolMismatch,"Worker did not return historical filtering, compatibility changes and scene validation.");
                if(value.ImportedFileBytes is null)
                    return new(ErrorCode.ProtocolMismatch,"Worker did not return the actual retained input file length.");
                if(value.ImportedFileBytes<0||value.ImportedFileBytes>F11InputPolicy.ImportBytes)
                    return new(ErrorCode.ImportFailed,"实际文件字节数超过 500,000,000 bytes，已拒绝导入。");
                if(value.ObjectCount<0||value.ObjectCount>F11InputPolicy.ImportObjects)
                    return new(ErrorCode.ImportFailed,"对象数超过 2000，已拒绝导入。");
                if(value.TriangleCount<0||value.TriangleCount>F11InputPolicy.ImportTriangles)
                    return new(ErrorCode.ImportFailed,"三角面总数超过 20,000,000，已拒绝导入。");
            }
            if(deadline.Expired||timeout.IsCancellationRequested)return TimeoutOutcome(input is not null);
            linked.Token.ThrowIfCancellationRequested();
            // Worker must atomically recheck generation + its bound deadline at publication. Never use WaitAsync to abandon commit.
            var publication=await transaction.CommitAsync(catalog,deadline,linked.Token);
            if(!publication.IsSuccess)return new(publication.ErrorCode,publication.Message);
            operation.Committed=true;
            var receipt=publication.Value;
            if(receipt is null||receipt.WorkerGeneration!=catalog.WorkerGeneration||receipt.InputGeneration!=catalog.InputGeneration+1
                ||!receipt.PreviousSlicesAndJobsInvalidated)
                return new(ErrorCode.ProtocolMismatch,"Worker committed but returned an invalid publication receipt.",Committed:true);
            // A successful atomic commit remains success after late cancellation or reply delay.
            return new(ErrorCode.Success,value.SceneValidation?.IsSuccess==false?value.SceneValidation.Message:null,Committed:true,InputGeneration:receipt.InputGeneration,
                CompatibilityChanges:value.CompatibilityChanges,SceneValidation:value.SceneValidation);
        }
        catch(OperationCanceledException)
        {return timeout.IsCancellationRequested&&!caller.IsCancellationRequested?TimeoutOutcome(input is not null):new(ErrorCode.Cancelled);}
        catch(EncoderFallbackException exception){return new(ErrorCode.ConfigurationInvalid,exception.Message);}
        catch(Exception exception)when(exception is IOException or UnauthorizedAccessException)
        {return new(ErrorCode.IoError,exception.Message);}
    }
    private static F11InputOutcome TimeoutOutcome(bool historical)=>new(ErrorCode.Cancelled,
        historical?"导入超过 120 s，已拒绝；等待底层终端结束后保持旧工程。":"配置校验超过 2 s，整次拒绝；等待底层终端结束后保持旧配置。");
    private static F11InputOutcome? GuardKeys(string json,F11InputCatalog catalog)
    {
        try
        {
            using var document=JsonDocument.Parse(json);
            if(document.RootElement.ValueKind!=JsonValueKind.Object)return null;
            var count=0;var rejected=new SortedSet<string>(StringComparer.Ordinal);
            foreach(var property in document.RootElement.EnumerateObject())
            {
                if(++count>F11InputPolicy.ConfigurationKeys)return new(ErrorCode.ConfigurationInvalid,"配置键数超过 5000，整次拒绝。");
                if(!catalog.CurrentConfigurationKeys.Contains(property.Name)||property.Name==F11InputPolicy.CalibrationKey
                    ||property.Name.StartsWith("u1tco_",StringComparison.Ordinal)&&!catalog.NativeSwitchTypes.ContainsKey(property.Name))
                    rejected.Add(property.Name);
            }
            return rejected.Count==0?null:new(ErrorCode.ConfigurationInvalid,"未知或禁止手动编辑的键："+string.Join(", ",rejected),RejectedKeys:rejected.ToArray());
        }
        catch(JsonException){return null;}
    }
}
