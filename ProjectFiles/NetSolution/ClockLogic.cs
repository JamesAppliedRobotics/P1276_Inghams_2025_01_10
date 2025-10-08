#region Using directives
using System;
using FTOptix.NetLogic;
using UAManagedCore;
using FTOptix.MQTTClient;
using FTOptix.MQTTBroker;
using FTOptix.OmronEthernetIP;
using FTOptix.CommunicationDriver;
using FTOptix.RAEtherNetIP;
using FTOptix.Alarm;
using FTOptix.Recipe;
using FTOptix.SQLiteStore;
using FTOptix.Store;
using FTOptix.EventLogger;
using FTOptix.DataLogger;
#endregion

public class ClockLogic : BaseNetLogic
{
    public override void Start()
    {
        periodicTask = new PeriodicTask(UpdateTime, 1000, LogicObject);
        periodicTask.Start();
    }

    public override void Stop()
    {
        periodicTask.Dispose();
        periodicTask = null;
    }

    private void UpdateTime()
    {
        LogicObject.GetVariable("Time").Value = DateTime.Now;
        LogicObject.GetVariable("UTCTime").Value = DateTime.UtcNow;
    }

    private PeriodicTask periodicTask;
}
