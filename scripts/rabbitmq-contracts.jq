"Endatix.Messaging.Tests.RabbitMqTransportTests." as $suite |
[
  "Publish_TwoBoundQueues_EachReceivesOneIntactCopy",
  "Publish_UnboundTopic_ThrowsUnroutableMessageException",
  "Publish_SameMessageIdTwice_DeliversBothCopies",
  "Redrive_PoisonMessage_RestoresOriginalEnvelopeToItsQueue",
  "Consume_Retry_DeadLettersAfterCountedRedeliveries",
  "Consume_SubscriberStartsLate_ReceivesPreviouslyPublishedMessage",
  "Publish_TransportRestarts_ConfirmedMessageSurvives",
  "Consume_ProcessKilledWithDeliveryInFlight_RedeliversTheMessage"
] as $expected |
[.[].results.tests[] | select(.name | startswith($suite))] |
(map(.name | ltrimstr($suite)) | sort) == ($expected | sort) and all(.status == "passed")
