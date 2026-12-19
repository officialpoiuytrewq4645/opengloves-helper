//only compiles if BTSerial is set because it won't compile for a non-compatible board
#if COMMUNICATION == COMM_BTSERIAL
#include "BluetoothSerial.h"
class BTSerialCommunication : public ICommunication {
  private:
    bool m_isOpen;
    BluetoothSerial m_SerialBT;
    
  public:
    BTSerialCommunication() {
      m_isOpen = false;
    }

    bool isOpen(){
      return m_isOpen;
    }

    void start(){
      m_SerialBT.begin(BTSERIAL_DEVICE_NAME);
      #if BT_ECHO
      Serial.begin(SERIAL_BAUD_RATE);
      Serial.println("The device started, now you can pair it with bluetooth!");
      #endif
      m_isOpen = true;
    }

    void output(char* data){
      m_SerialBT.print(data);
      #if BT_ECHO
      Serial.print(data);
      Serial.flush();
      #endif
    }

    //non-blocking: collects bytes until a full line has arrived (readStringUntil stalled the loop up to 1s)
    bool readData(char* input){
      static char buffer[COMMAND_BUFFER_SIZE];
      static int length = 0;
      while (m_SerialBT.available()){
        char next = m_SerialBT.read();
        if (next == '\n' || next == '\r'){
          if (length == 0) continue;
          buffer[length] = 0;
          strcpy(input, buffer);
          length = 0;
          return true;
        }
        if (length < COMMAND_BUFFER_SIZE - 1) buffer[length++] = next;
        else length = 0; //overlong line, drop it
      }
      return false;
    }
};
#endif
